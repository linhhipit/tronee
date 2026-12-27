using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    private static Task<DepositPaymentState> ReadDepositAsync(Scenario test) => test.RunAsync(async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        return await new PaymentStore(db).ReadDepositStateAsync(test.Rental, default);
    });

    [FixtureFact(OptIn)]
    public async Task DepositState_DistinguishesUnopenedRequestAndObservedFunds()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(test));
        var scope = new PaymentScope(null, null, test.Rental);
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Fund, new Fund(test.Fund.AccountId)));
        Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(test));
        var transfer = new Transfer(request.ConnectionId, "candidate", request.ReferenceCode, scope, request.Amount,
            "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Candidate, (await test.SaveAsync(transfer)).Review);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_RequiresReadCommittedAndExistingDeposit()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        await test.RunAsync(async db =>
        {
            var store = new PaymentStore(db);
            Task<DepositPaymentState> Read() => store.ReadDepositStateAsync(test.Rental, default);
            await Assert.ThrowsAsync<InvalidOperationException>(Read);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            return await Assert.ThrowsAsync<InvalidOperationException>(Read);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadDepositAsync(test with { Rental = Guid.NewGuid() }));
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_ReadFailurePropagates()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        var failure = await Assert.ThrowsAsync<PostgresException>(() => ReadDepositAsync(test));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, failure.SqlState);
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_ReportedIdAloneIsVisibleUntilRollback()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var transfer = new Transfer(test.Fund.ConnectionId, "rollback", null, new(null, null, test.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var state = await test.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var store = new PaymentStore(db);
            Assert.Equal(TransferReview.Unmatched, (await store.ObserveAsync(transfer, fixture.Clock, default)).Review);
            var result = await store.ReadDepositStateAsync(test.Rental, default);
            await tx.RollbackAsync();
            return result;
        });
        Assert.Equal(DepositPaymentState.ReconciliationRequired, state);
        Assert.False(await test.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_InvalidScopeStillFlagsReportedDeposit()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, test.Rental);
        Assert.False(scope.IsValid);
        var transfer = new Transfer(test.Fund.ConnectionId, "invalid", "unknown", scope,
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Unmatched, (await test.SaveAsync(transfer)).Review);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_ObservationFirstFlagsBothDepositsAfterCommit()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(null, null, a.Rental),
            a.Fund, new Fund(a.Fund.AccountId)));
        var transfer = new Transfer(request.ConnectionId, "crossed", request.ReferenceCode, new(null, null, b.Rental),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var (observation, state) = await fixture.RaceAsync("INSERT INTO \"BankTransactions\"",
            () => a.SaveAsync(transfer), () => ReadDepositAsync(b));
        Assert.Equal(TransferReview.Mismatch, observation.Review);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, state);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(a));
        var saved = await a.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync());
        Assert.Equal(request.Id, saved.PaymentRequestId);
        Assert.Equal(b.Rental, saved.ReportedDepositId);
    }

    [FixtureFact(OptIn)]
    public async Task DepositState_ReadFirstBlocksObservationUntilTransactionEnds()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var other = await SetupAsync(fixture);
        var transfer = new Transfer(test.Fund.ConnectionId, "reported", null, new(null, null, test.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var (state, observation) = await fixture.RaceAsync("FROM \"BankTransactions\"",
            () => ReadDepositAsync(test), () => test.SaveAsync(transfer));
        Assert.Equal(DepositPaymentState.NoEvidence, state);
        Assert.Equal(TransferReview.Unmatched, observation.Review);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(test));
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(other));
    }
}
