using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task PendingIntake_ReportedDepositWithoutRequestBlocksOnlyItsScope()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var u = await SetupAsync(fixture);
        var original = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(null, null, a.Rental),
            a.Fund, new Fund(a.Fund.AccountId)));
        var pending = new Pending([a.Rental, b.Rental]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await b.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            Guid[] page = [b.Rental, u.Rental];
            var store = new PaymentStore(db, new Intake(db, token, pending, page));
            Assert.Equal(b.Rental, Assert.Single(await store.FindSignaledDepositsAsync(page, token)));
            store = new PaymentStore(db, new Intake(db, token, pending, [b.Rental]));
            Assert.Equal(DepositPaymentState.ReconciliationRequired,
                await store.ReadDepositStateAsync(b.Rental, token));
            return true;
        });
        Assert.Null(await OpenWithIntakeAsync(b, pending));
        var clean = Assert.IsType<PaymentRequestRow>(await OpenWithIntakeAsync(u, pending));
        var saved = await b.RunAsync(db => db.Set<PaymentRequestRow>().ToListAsync());
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, row => row.Id == original.Id && row.RentalDepositId == a.Rental);
        Assert.Contains(saved, row => row.Id == clean.Id && row.RentalDepositId == u.Rental);
    }

    [FixtureFact(OptIn)]
    public async Task PendingIntake_ReferenceIsScopedToConnection()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var b = await SetupAsync(fixture);
        var u = await SetupAsync(fixture);
        Assert.Equal(b.Fund.ReferenceCode, u.Fund.ReferenceCode);
        Assert.NotEqual(b.Fund.ConnectionId, u.Fund.ConnectionId);
        var pending = new Pending([], b.Fund);
        Assert.Null(await OpenWithIntakeAsync(b, pending));
        var clean = Assert.IsType<PaymentRequestRow>(await OpenWithIntakeAsync(u, pending));
        Assert.Equal(clean.Id, await b.RunAsync(db => db.Set<PaymentRequestRow>().Select(r => r.Id).SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task PendingIntake_InvoiceHoldRejectsExactRetry()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var b = await SetupAsync(fixture);
        var original = Assert.IsType<PaymentRequestRow>(await b.OpenAsync(new(b.Invoice, 1, null), b.Owner));
        var replay = Assert.IsType<PaymentRequestRow>(await OpenWithIntakeAsync(b, new([]), invoice: true));
        Assert.Equal(original.Id, replay.Id);
        Assert.Null(await OpenWithIntakeAsync(b, new([], Invoice: b.Invoice), invoice: true));
        Assert.Equivalent(original, await b.RunAsync(db => db.Set<PaymentRequestRow>().SingleAsync()), strict: true);
    }

    [FixtureFact(OptIn)]
    public async Task PendingIntake_ReadFailureRollsBackOpen()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var b = await SetupAsync(fixture);
        var failure = new IOException("Intake unavailable");
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() =>
            OpenWithIntakeAsync(b, new([], Read: (_, _) => throw failure))));
        Assert.False(await b.RunAsync(db => db.Set<PaymentRequestRow>().AnyAsync()));
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(b));
    }

    [FixtureFact(OptIn)]
    public async Task PendingIntake_ReadAfterDepositLockSeesCommittedMarker()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var b = await SetupAsync(fixture);
        // Only the fake uses a newly committed request as a marker. The store alone returns UnresolvedRequest.
        var pending = new Pending([], Read: (db, token) =>
            db.Set<PaymentRequestRow>().AnyAsync(row => row.RentalDepositId == b.Rental, token));
        var (opened, state) = await fixture.RaceAsync("INSERT INTO \"PaymentRequests\"",
            () => b.OpenAsync(new(null, null, b.Rental), b.Fund, new Fund(b.Fund.AccountId)),
            () => b.RunAsync(async db =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
                var store = new PaymentStore(db, new Intake(db, timeout.Token, pending, [b.Rental]));
                return await store.ReadDepositStateAsync(b.Rental, timeout.Token);
            }));
        Assert.NotNull(opened);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, state);
        Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(b));
    }

    private static Task<PaymentRequestRow?> OpenWithIntakeAsync(Scenario test, Pending pending, bool invoice = false)
        => test.RunAsync(async db =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            var rentals = new PostgresRentalRepository(db, new(db), new(new(new NotificationStore(db))),
                new(default, default), test.Fixture.Clock, new DepositPaymentSignals(new PaymentStore(db)));
            var target = await rentals.FindTargetAsync(test.Rental, token);
            return await rentals.ForTargetAsync(target!, tx =>
            {
                var destination = invoice ? test.Owner : test.Fund;
                var source = new Intake(db, token, pending, invoice ? [] : [test.Rental],
                    destination, invoice ? test.Invoice : null);
                return new PaymentStore(db, source).OpenAsync(tx, test.Tenant,
                    invoice ? new(test.Invoice, 1, null) : new(null, null, test.Rental),
                    destination, invoice ? null : new Fund(destination.AccountId), test.Fixture.Clock, token);
            }, token);
        });

    private sealed record Pending(Guid[] Deposits, PaymentDestination? Reference = null, Guid? Invoice = null,
        Func<TroneeDbContext, CancellationToken, Task<bool>>? Read = null);

    private sealed class Intake(TroneeDbContext expected, CancellationToken caller, Pending pending,
        Guid[] scope, PaymentDestination? destination = null, Guid? invoice = null) : IPaymentIntakeBlocks
    {
        private readonly IDbContextTransaction transaction = expected.Database.CurrentTransaction!;

        private void Check(TroneeDbContext db, CancellationToken token)
        {
            Assert.Same(expected, db);
            Assert.Same(transaction, db.Database.CurrentTransaction);
            Assert.Equal(IsolationLevel.ReadCommitted, transaction.GetDbTransaction().IsolationLevel);
            Assert.Equal(caller, token);
        }

        public async Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token)
        {
            Check(db, token);
            Assert.Equal(scope.Order(), ids.Order());
            if (pending.Read is not null && await pending.Read(db, token))
                return ids.ToHashSet();
            // Deliberately include out-of-page IDs to exercise the store's final intersection.
            return pending.Deposits.ToHashSet();
        }

        public Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token)
        {
            Check(db, token);
            Assert.Equal(invoice, invoiceId);
            return Task.FromResult(pending.Invoice == invoiceId);
        }

        public Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token)
        {
            Check(db, token);
            Assert.Equal(destination!.ConnectionId, connectionId);
            Assert.Equal(destination.ReferenceCode, reference);
            return Task.FromResult(pending.Reference?.ConnectionId == connectionId &&
                pending.Reference.ReferenceCode == reference);
        }
    }
}
