using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task EarlyDeposit_CommittedObservationBeforeAcceptanceBlocksDifferentReference() =>
        EarlyDepositAsync(commit: true);

    [FixtureFact(OptIn)]
    public Task EarlyDeposit_RolledBackObservationAllowsDifferentReference() =>
        EarlyDepositAsync(commit: false);

    [FixtureFact(OptIn)]
    public async Task EarlyDeposit_AcceptanceFirstPreservesObservationAndBlocksOpening()
    {
        var gate = new DepositGate();
        await using var fixture = await StartEarlyDepositAsync(gate);
        var (b, _) = await PendingDepositAsync(fixture);
        var reached = gate.HoldNextCommit();
        var accept = AcceptDepositAsync(b);
        Task<Observation> observation;
        try
        {
            var blocker = await reached.WaitAsync(TimeSpan.FromSeconds(15));
            await CheckPendingDepositAsync(b);
            var started = gate.NextTransaction();
            observation = b.SaveAsync(ReportedOnly(b) with { ReferenceCode = "X" });
            var waiting = await WaitingForAsync(b, observation, started, blocker);
            Assert.True(waiting);
            Assert.False(await b.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        Assert.Equal(RentalOutcome.Accepted, (await accept).Outcome);
        var result = await observation;
        Assert.Equal(ObservationResult.Recorded, result.Result);
        Assert.Equal(TransferReview.Unmatched, result.Review);
        await AssertRentalStateAsync(b, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(b));
        Assert.Null(await OpenDepositAsync(b));
        Assert.Empty(await DepositOrdersAsync(b));
    }

    [FixtureFact(OptIn)]
    public Task EarlyDeposit_SameReferenceWaitsForWriter() =>
        EarlyDepositAsync(commit: true, sameReference: true);

    private static async Task EarlyDepositAsync(bool commit, bool sameReference = false)
    {
        var gate = new DepositGate();
        await using var fixture = await StartEarlyDepositAsync(gate);
        var (b, unrelated) = await PendingDepositAsync(fixture);
        if (sameReference)
            b = b with { Fund = b.Fund with { ReferenceCode = "X" } };
        var transfer = ReportedOnly(b) with { ReferenceCode = "X" };
        var observed = await b.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var writer = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            var result = await new PaymentStore(db).ObserveAsync(transfer, fixture.Clock, default);
            Assert.Equal(ObservationResult.Recorded, result.Result);
            Assert.Equal(TransferReview.Unmatched, result.Review);
            await CheckPendingDepositAsync(b);
            Assert.False(await b.RunAsync(other => other.Set<BankTransactionRow>().AnyAsync()));

            // Allow serialization at either acceptance or opening. Neither may need a fixed lock type.
            var acceptPid = gate.NextTransaction();
            var accept = AcceptDepositAsync(b);
            var waiting = await WaitingForAsync(b, accept, acceptPid, writer);
            Task<PaymentRequestRow?>? open = null;
            if (!waiting)
            {
                Assert.Equal(RentalOutcome.Accepted, (await accept).Outcome);
                await AssertRentalStateAsync(b, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
                var openPid = gate.NextTransaction();
                open = OpenDepositAsync(b);
                waiting = await WaitingForAsync(b, open, openPid, writer);
            }

            var control = await OpenDepositAsync(unrelated).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(control);
            Assert.False(await b.RunAsync(other => other.Set<BankTransactionRow>().AnyAsync()));
            var before = await DepositOrdersAsync(b);
            if (commit)
                await tx.CommitAsync();
            else
                await tx.RollbackAsync();

            Assert.Equal(RentalOutcome.Accepted, (await accept).Outcome);
            var issued = await (open ?? OpenDepositAsync(b));
            return (result.Id, before, issued, waiting);
        });

        await AssertRentalStateAsync(b, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        var reports = await b.RunAsync(db => db.Set<BankTransactionRow>().ToListAsync());
        var after = await DepositOrdersAsync(b);
        var retry = await OpenDepositAsync(b);
        Console.WriteLine($"commit={commit} reference={b.Fund.ReferenceCode} orders={observed.before.Count}->{after.Count} reports=0->{reports.Count} retry={retry is not null}");
        if (commit)
        {
            var report = Assert.Single(reports);
            Assert.Equal(observed.Id, report.Id);
            Assert.Equal(transfer, report.Observation());
            Assert.Null(report.PaymentRequestId);
            Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(b));
            Assert.Null(retry);
            if (sameReference)
                Assert.True(observed.waiting);
            Assert.Equal((0, 0, false), (observed.before.Count, after.Count, observed.issued is not null));
        }
        else
        {
            Assert.Empty(reports);
            Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(b));
            var order = Assert.Single(after);
            Assert.Equal("Y", order.ReferenceCode);
            Assert.Equal(order.Id, observed.issued?.Id);
            Assert.Equal(order.Id, retry?.Id);
        }
    }

    private static Task<List<PaymentRequestRow>> DepositOrdersAsync(Scenario rental) =>
        rental.RunAsync(db => db.Set<PaymentRequestRow>().Where(r => r.RentalDepositId == rental.Rental).ToListAsync());

    private static Task<PaymentRequestRow?> OpenDepositAsync(Scenario rental) =>
        rental.OpenAsync(new(null, null, rental.Rental), rental.Fund, new Fund(rental.Fund.AccountId));

    private static Task<RentalResult> AcceptDepositAsync(Scenario rental) =>
        rental.Fixture.ServiceAsync<RentalRequestService, RentalResult>(service =>
            service.AcceptAsync(rental.Rental, rental.Landlord));

    private static async Task<RentalPostgresFixture> StartEarlyDepositAsync(DepositGate gate)
    {
        var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(gate));
        });
        fixture.Clock.Now = new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        return fixture;
    }

    private static async Task<(Scenario Pending, Scenario Control)> PendingDepositAsync(RentalPostgresFixture fixture)
    {
        var control = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner, whole: true));
        var pending = control with
        {
            Rental = id,
            Landlord = owner.Id,
            Tenant = tenant.Id,
            Fund = control.Fund with { ReferenceCode = "Y" }
        };
        await CheckPendingDepositAsync(pending);
        return (pending, control);
    }

    private static async Task CheckPendingDepositAsync(Scenario b)
    {
        Assert.Equal(RentalRequestStatus.Pending, await b.RunAsync(db => db.Set<RentalRequestRow>()
            .Where(r => r.Id == b.Rental).Select(r => r.Status).SingleAsync()));
        Assert.False(await b.RunAsync(db => db.Set<RentalDepositRow>().AnyAsync(d => d.RentalRequestId == b.Rental)));
    }

    private static async Task<bool> WaitingForAsync(Scenario b, Task operation, Task<int> started, int blocker)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if (await Task.WhenAny(operation, started).WaitAsync(timeout.Token) == operation)
            await operation;
        var pid = await started.WaitAsync(timeout.Token);
        Assert.NotEqual(blocker, pid);
        return await b.RunAsync(async db =>
        {
            while (!operation.IsCompleted)
            {
                if (await db.Database.SqlQuery<bool>($"SELECT {blocker} = ANY(pg_blocking_pids({pid})) AS \"Value\"")
                    .SingleAsync(timeout.Token))
                {
                    Console.WriteLine($"pg_blocking_pids({pid}) includes {blocker}");
                    return true;
                }
            }
            await operation;
            Console.WriteLine($"Backend {pid} completed before release of {blocker}");
            return false;
        });
    }

    private sealed class DepositGate : DbTransactionInterceptor
    {
        private TaskCompletionSource<int>? next;

        private TaskCompletionSource<int>? committing;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> HoldNextCommit()
        {
            committing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return committing.Task;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref committing, null) is { } hold)
            {
                hold.SetResult(((NpgsqlConnection)transaction.Connection!).ProcessID);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }

        public Task<int> NextTransaction()
        {
            next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return next.Task;
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref next, null)?.TrySetResult(((NpgsqlConnection)connection).ProcessID);
            return ValueTask.FromResult(result);
        }
    }
}
