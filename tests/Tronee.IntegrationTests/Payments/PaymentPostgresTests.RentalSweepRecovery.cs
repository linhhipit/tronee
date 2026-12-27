using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task RentalSweepRecovery_ExpiresOnceAndPreservesConflictingEvidence()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await OpenLimitRequestAsync(rental);
        var original = new Transfer(request.ConnectionId, "recovery", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await rental.SaveAsync(original);
        var variant = original with { Amount = original.Amount + 1 };
        Assert.Equal(ObservationResult.Conflict, (await rental.SaveAsync(variant)).Result);
        var conflict = await rental.RunAsync(db => db.Set<BankTransactionConflictRow>().AsNoTracking().SingleAsync());
        var payments = await PaymentVersionsAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);

        fixture.Clock.Now = limit;
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        var expired = await fixture.SweepAsync();
        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"BankTransactions\"");
        fixture.Clock.Now = limit.AddMicroseconds(1);
        // Count both passes so recovery does not require a hold beyond the limit.
        Assert.Equal(1, expired + await fixture.SweepAsync());
        var added = await RentalLimitRace_CheckAsync(rental, request, before);
        await AssertEvidenceAsync();

        fixture.Clock.Now = limit.AddDays(1);
        Assert.Equal(ObservationResult.Conflict, (await rental.SaveAsync(variant)).Result);
        await RetryLimitAsync(rental);
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(added, await RentalLimitRace_CheckAsync(rental, request, before));
        await AssertEvidenceAsync();

        async Task AssertEvidenceAsync()
        {
            Assert.Equal(limit, await LimitAsync(fixture));
            Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
            Assert.Equal(payments, await PaymentVersionsAsync(fixture));
            Assert.Equivalent(conflict, await rental.RunAsync(db => db.Set<BankTransactionConflictRow>()
                .AsNoTracking().SingleAsync()), strict: true);
            Assert.Equal(before.Concat(added).Order(), await NoticeIdsAsync(fixture));
        }
    }
}
