using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;
using InvoiceQrState = Tronee.Api.Features.Payments.Persistence.InvoiceQrState;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task EarlyInvoice_ConflictPreventsEdit() => EarlyInvoiceAsync(edit: true, rollback: false);

    [FixtureFact(OptIn)]
    public Task EarlyInvoice_ConflictPreventsDifferentReference() => EarlyInvoiceAsync(edit: false, rollback: false);

    [FixtureFact(OptIn)]
    public Task EarlyInvoice_RollbackAllowsEdit() => EarlyInvoiceAsync(edit: true, rollback: true);

    [FixtureFact(OptIn)]
    public Task EarlyInvoice_RollbackAllowsDifferentReference() => EarlyInvoiceAsync(edit: false, rollback: true);

    [FixtureFact(OptIn)]
    public async Task EarlyInvoice_IssueFirstDelaysObservationUntilCommit()
    {
        await using var fixture = await StartRentalSignalAsync();
        var a = await SetupAsync(fixture);
        var (b, original, variant) = await FutureInvoiceAsync(a);
        // RaceAsync confirms the observer waits on the issuer via pg_blocking_pids before releasing the INSERT.
        var (issued, observation) = await fixture.RaceAsync("INSERT INTO \"Invoices\"",
            () => IssueFebruaryAsync(b), () => b.SaveAsync(variant));
        Assert.Equal(new InvoiceIssued(b.Invoice, true), issued.Issued);
        Assert.Equal(new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch), observation);
        Assert.Equal(InvoiceRefusal.Locked, (await b.EditAsync()).Refused?.Reason);
        Assert.Null(await b.OpenAsync(variant.Scope, b.Owner));
        Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
    }

    private static async Task<(Scenario B, Observation Original, Transfer Variant)> FutureInvoiceAsync(Scenario a)
    {
        a.Fixture.Clock.Now = new DateTimeOffset(2027, 3, 4, 16, 59, 59, TimeSpan.Zero);
        var b = a with { Invoice = Guid.NewGuid(), Owner = a.Owner with { ReferenceCode = "Y" } };
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null), a.Owner));
        var x = new Transfer(request.ConnectionId, "X", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, a.Fixture.Clock.Now);
        var original = await a.SaveAsync(x);
        Assert.Equal(ObservationResult.Recorded, original.Result);
        return (b, original, x with { Scope = new(b.Invoice, 1, null) });
    }

    private static Task<(InvoiceIssued? Issued, InvoiceRefused? Refused)> IssueFebruaryAsync(Scenario b,
        TaskCompletionSource<int>? issuer = null, Guid? actor = null) =>
        b.Fixture.ServiceAsync<IServiceProvider, (InvoiceIssued?, InvoiceRefused?)>(async services =>
        {
            if (issuer is not null)
            {
                var db = services.GetRequiredService<TroneeDbContext>();
                await db.Database.OpenConnectionAsync();
                issuer.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            }
            return await services.GetRequiredService<InvoiceIssuing>().IssueAsync(actor ?? b.Landlord,
                b.Invoice, new(b.Rental, new DateOnly(2027, 2, 1), [], []), default);
        });

    private static async Task EarlyInvoiceAsync(bool edit, bool rollback)
    {
        await using var fixture = await StartRentalSignalAsync();
        var a = await SetupAsync(fixture);
        var unrelated = await SetupAsync(fixture);
        var (b, original, variant) = await FutureInvoiceAsync(a);
        var conflict = new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch);
        var release = fixture.Clock.Now.AddSeconds(1);
        var waited = await a.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(conflict, await new PaymentStore(db).ObserveAsync(variant, fixture.Clock, default));
            Assert.False(await b.RunAsync(other => other.Set<BankTransactionConflictRow>().AnyAsync()));
            Assert.Equal(InvoiceRefusal.ContractNotFound, (await IssueFebruaryAsync(b, actor: unrelated.Landlord)
                .WaitAsync(TimeSpan.FromSeconds(10))).Refused?.Reason);
            var issuer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var issue = IssueFebruaryAsync(b, issuer);
            var pid = await issuer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID, pid);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var blocked = false;
            while (!issue.IsCompleted)
            {
                if (await db.Database.SqlQuery<bool>($"""
                    SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value"
                    """).SingleAsync(timeout.Token))
                {
                    blocked = true;
                    break;
                }
                await Task.Yield();
            }
            Assert.NotNull(await unrelated.OpenAsync(new(unrelated.Invoice, 1, null), unrelated.Owner)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            if (blocked)
                Assert.False(await b.RunAsync(other => other.Set<InvoiceRow>().AnyAsync(row => row.Id == b.Invoice)));
            else
                await CheckActionAsync();

            fixture.Clock.Now = release;
            if (rollback)
                await tx.RollbackAsync();
            else
                await tx.CommitAsync();
            if (blocked)
                await CheckActionAsync();
            return blocked;

            async Task CheckActionAsync()
            {
                Assert.Equal(new InvoiceIssued(b.Invoice, true), (await issue).Issued);
                if (edit)
                {
                    var result = await b.EditAsync();
                    if (rollback)
                        Assert.NotNull(result.Opened);
                    else
                        Assert.Equal(InvoiceRefusal.Locked, result.Refused?.Reason);
                }
                else
                    Assert.Equal(rollback, await b.OpenAsync(variant.Scope, b.Owner) is not null);
            }
        });

        Assert.True(waited);
        Assert.Equal(new InvoiceIssued(b.Invoice, false), (await IssueFebruaryAsync(b)).Issued);
        Assert.Equal(original with { Result = ObservationResult.Replay },
            await a.SaveAsync(variant with { Scope = new(a.Invoice, 1, null) }));
        if (!rollback)
        {
            Assert.Equal(conflict, await b.SaveAsync(variant));
            Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
        }
        Assert.Equal(InvoiceQrState.Reconciliation, await a.StateAsync());
        var invoice = await b.RunAsync(db => db.Set<InvoiceRow>().SingleAsync(row => row.Id == b.Invoice));
        Assert.Equal(release, invoice.CreatedAt);
        Assert.Equal(release, invoice.IssuedAt);
        Assert.Equal(new DateOnly(2027, 4, 5), invoice.DueDate);
        Assert.Equal(rollback && edit, invoice.EditingStartedAt.HasValue);
        Assert.Null(invoice.PaidAt);
        var orders = await b.RunAsync(db => db.Set<PaymentRequestRow>().Where(row => row.InvoiceId == b.Invoice).ToListAsync());
        if (rollback && !edit)
            Assert.Equal("Y", Assert.Single(orders).ReferenceCode);
        else
            Assert.Empty(orders);
        Assert.Equal(original.Id, (await a.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync())).Id);
        var variants = await b.RunAsync(db => db.Set<BankTransactionConflictRow>().ToListAsync());
        if (rollback)
            Assert.Empty(variants);
        else
        {
            var evidence = Assert.Single(variants);
            Assert.Equal(original.Id, evidence.BankTransactionId);
            Assert.Equal(b.Invoice, evidence.ReportedInvoiceId);
        }
    }
}
