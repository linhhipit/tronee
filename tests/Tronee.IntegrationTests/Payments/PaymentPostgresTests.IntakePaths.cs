using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task IntakePaths_TenantPageUsesRepeatableReadOnlyForHints()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var landlord = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        async Task<Guid> AcceptAsync()
        {
            fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
            var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(landlord));
            (await fixture.AcceptAsync(landlord, id)).EnsureSuccessStatusCode();
            return id;
        }

        var clear = await AcceptAsync();
        var held = await AcceptAsync();
        var skipped = await AcceptAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await fixture.ServiceAsync<IServiceProvider, bool>(async services =>
        {
            var db = services.GetRequiredService<TroneeDbContext>();
            var source = new PathIntake(db, token, [held, skipped]) { Isolation = IsolationLevel.RepeatableRead };
            var signals = new DepositPaymentSignals(new PaymentStore(db, source));
            var queries = ActivatorUtilities.CreateInstance<RentalRequestQueries>(services, signals);
            var page = await queries.ListForTenantAsync(tenant.Id, null, 1, token);
            Assert.Equal(3, page.Total);
            Assert.Equal(new[] { held, clear }, page.Items.Select(item => item.Id));
            Assert.False(page.Items[0].CanWithdraw);
            Assert.True(page.Items[1].CanWithdraw);
            Assert.Equal(new[] { held, clear }.Order(), Assert.Single(source.Reads).Order());
            Assert.Null(db.Database.CurrentTransaction);

            // Observe the exact result and transaction before the caller disposes its snapshot.
            await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            source.ExpectedTransaction = snapshot;
            Assert.Equal(held, Assert.Single(await signals.FindSignaledDepositsAsync([held, clear], token)));
            Assert.Same(snapshot, db.Database.CurrentTransaction);
            await Assert.ThrowsAsync<InvalidOperationException>(() => signals.HasSignalAsync(held, token));
            Assert.Equal(2, source.Reads.Count);
            Assert.False(await db.Set<PaymentRequestRow>().AnyAsync(token));
            Assert.Equal(3, await db.Set<RentalDepositRow>().CountAsync(row =>
                row.Status == RentalDepositStatus.PendingPayment, token));
            await snapshot.CommitAsync(token);
            return true;
        });
    }

    [FixtureFact(OptIn)]
    public async Task IntakePaths_StandaloneHintsReleaseReadCommittedEvenOnFailure()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await test.RunAsync(async db =>
        {
            var source = new PathIntake(db, token, [test.Rental]);
            var signals = new DepositPaymentSignals(new PaymentStore(db, source));
            Task<IReadOnlySet<Guid>> ReadAsync() => signals.FindSignaledDepositsAsync([test.Rental], token);
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(test.Rental, Assert.Single(await ReadAsync()));
            Assert.Null(db.Database.CurrentTransaction);
            source.Failure = new IOException("Pending intake unavailable");
            Assert.Same(source.Failure, await Assert.ThrowsAsync<IOException>(ReadAsync));
            Assert.Null(db.Database.CurrentTransaction);
            source.Failure = null;
            Assert.Equal(test.Rental, Assert.Single(await ReadAsync()));
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(3, source.Reads.Count);
            Assert.All(source.Reads, ids => Assert.Equal(test.Rental, Assert.Single(ids)));
            return true;
        });
    }

    [FixtureFact(OptIn)]
    public async Task IntakePaths_ScopedContextDriftStopsBeforeAdapterAndRecovers()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await fixture.ServiceAsync<IServiceProvider, bool>(async host =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(host.GetRequiredService<DbContextOptions<TroneeDbContext>>());
            services.AddScoped<TroneeDbContext>();
            services.AddScoped<IPaymentIntakeBlocks>(sp =>
                new PathIntake(sp.GetRequiredService<TroneeDbContext>(), token, [test.Rental]));
            var validate = services.AddPaymentStoreWithRequiredIntake();
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            validate();
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<PaymentStore>();
            var source = Assert.IsType<PathIntake>(scope.ServiceProvider.GetRequiredService<IPaymentIntakeBlocks>());
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            source.OtherContext = host.GetRequiredService<TroneeDbContext>();
            Assert.NotSame(db, source.Context);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.FindSignaledDepositsAsync([test.Rental], token));
            Assert.Empty(source.Reads);
            Assert.Null(db.Database.CurrentTransaction);
            source.OtherContext = null;
            Assert.Equal(test.Rental, Assert.Single(await store.FindSignaledDepositsAsync([test.Rental], token)));
            Assert.Equal(test.Rental, Assert.Single(Assert.Single(source.Reads)));
            Assert.Null(db.Database.CurrentTransaction);
            return true;
        });
    }

    [FixtureFact(OptIn)]
    public async Task IntakePaths_InvoiceEditStaysUnchangedUntilHoldClears()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        Task<InvoiceEditResult> BeginAsync(Guid? hold) =>
            fixture.ServiceAsync<IServiceProvider, InvoiceEditResult>(async services =>
            {
                var db = services.GetRequiredService<TroneeDbContext>();
                var source = new PathIntake(db, token, []) { HeldInvoice = hold };
                var payments = new InvoicePaymentSource(new PaymentStore(db, source));
                var issuing = ActivatorUtilities.CreateInstance<InvoiceIssuing>(services, payments);
                var result = await issuing.EditAsync(test.Landlord, test.Invoice, new(InvoiceAction.Begin, 1), token);
                Assert.Equal(test.Invoice, Assert.Single(source.Invoices));
                Assert.Null(db.Database.CurrentTransaction);
                return result;
            });

        var before = await test.RunAsync(db => db.Set<InvoiceRow>().SingleAsync());
        var revision = await test.RunAsync(db => db.Set<InvoiceRevisionRow>().SingleAsync());
        var item = await test.RunAsync(db => db.Set<InvoiceItemRow>().SingleAsync());
        Assert.Null(before.EditingStartedAt);
        Assert.Equal(1, before.Revision);
        var blocked = await BeginAsync(test.Invoice);
        Assert.Equal(InvoiceRefusal.Locked, blocked.Refused?.Reason);
        Assert.Null(blocked.Opened);
        Assert.Equal(before, await test.RunAsync(db => db.Set<InvoiceRow>().SingleAsync()));
        Assert.Equal(revision, await test.RunAsync(db => db.Set<InvoiceRevisionRow>().SingleAsync()));
        Assert.Equivalent(item, await test.RunAsync(db => db.Set<InvoiceItemRow>().SingleAsync()), strict: true);
        Assert.False(await test.RunAsync(db => db.Set<PaymentRequestRow>().AnyAsync()));
        var retry = await BeginAsync(null);
        Assert.Null(retry.Refused);
        Assert.NotNull(retry.Opened);
        var saved = await test.RunAsync(db => db.Set<InvoiceRow>().SingleAsync());
        Assert.NotNull(saved.EditingStartedAt);
        Assert.Equal(before, saved with { EditingStartedAt = null });
    }

    private sealed class PathIntake(TroneeDbContext expected, CancellationToken caller, Guid[] deposits)
        : IScopedPaymentIntakeBlocks
    {
        public TroneeDbContext? OtherContext { get; set; }
        public TroneeDbContext Context => OtherContext ?? expected;
        public IsolationLevel Isolation { get; init; } = IsolationLevel.ReadCommitted;
        public IDbContextTransaction? ExpectedTransaction { get; set; }
        public IOException? Failure { get; set; }
        public Guid? HeldInvoice { get; init; }
        public List<Guid[]> Reads { get; } = [];
        public List<Guid> Invoices { get; } = [];

        private void Check(TroneeDbContext db, CancellationToken token)
        {
            Assert.Same(expected, db);
            Assert.Equal(caller, token);
            var transaction = db.Database.CurrentTransaction;
            Assert.NotNull(transaction);
            Assert.Equal(Isolation, transaction.GetDbTransaction().IsolationLevel);
            if (ExpectedTransaction is not null)
                Assert.Same(ExpectedTransaction, transaction);
        }

        public Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token)
        {
            Reads.Add([.. ids]);
            Check(db, token);
            if (Failure is not null)
                throw Failure;
            return Task.FromResult<IReadOnlySet<Guid>>(deposits.ToHashSet());
        }

        public Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token)
        {
            Invoices.Add(invoiceId);
            Check(db, token);
            return Task.FromResult(HeldInvoice == invoiceId);
        }

        public Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token)
            => throw new NotSupportedException();
    }
}
