using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task Pay07_OneTickAfterDeadlineIsLate() =>
        CheckDepositTimeAsync((_, deadline) => (deadline.AddTicks(1), deadline.AddMinutes(1)), TransferReview.Mismatch);

    [FixtureFact(OptIn)]
    public Task Pay07_NineTicksAfterDeadlineAreLate() =>
        CheckDepositTimeAsync((_, deadline) => (deadline.AddTicks(9), deadline.AddMinutes(1)), TransferReview.Mismatch);

    [FixtureFact(OptIn)]
    public Task Pay07_LateObservationKeepsDeadlineInclusive() =>
        CheckDepositTimeAsync((_, deadline) => (deadline, deadline.AddMinutes(1)), TransferReview.Candidate, creationTicks: 0);

    [FixtureFact(OptIn)]
    public Task Pay07_OneTickBeforeCreationIsTooEarly() =>
        CheckDepositTimeAsync((created, _) => (created.AddTicks(-1), created.AddMinutes(1)), TransferReview.Mismatch);

    [FixtureFact(OptIn)]
    public Task Pay07_CreationIsInclusive() =>
        CheckDepositTimeAsync((created, _) => (created, created.AddMinutes(1)), TransferReview.Candidate);

    [FixtureFact(OptIn)]
    public Task Pay07_OneTickAfterObservationIsInTheFuture() =>
        CheckDepositTimeAsync((created, _) => (created.AddMinutes(1).AddTicks(1), created.AddMinutes(1)), TransferReview.Mismatch);

    [FixtureFact(OptIn)]
    public Task Pay07_ObservationIsInclusive() =>
        CheckDepositTimeAsync((created, _) => (created.AddMinutes(1), created.AddMinutes(1)), TransferReview.Candidate);

    private static async Task CheckDepositTimeAsync(
        Func<DateTimeOffset, DateTimeOffset, (DateTimeOffset Occurred, DateTimeOffset Observed)> times,
        TransferReview expected, int creationTicks = 5)
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var deposit = await test.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        Assert.Equal(RentalDepositStatus.PendingPayment, deposit.Status);
        var scope = new PaymentScope(null, null, test.Rental);
        var created = deposit.CreatedAt.AddMinutes(1).AddTicks(creationTicks);
        fixture.Clock.Now = created;
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Fund, new Fund(test.Fund.AccountId)));
        var (occurred, observed) = times(created, deposit.PaymentDeadlineAt);
        fixture.Clock.Now = observed;
        var transfer = new Transfer(request.ConnectionId, "precision", request.ReferenceCode, scope, request.Amount,
            "VND", TransferDirection.Incoming, occurred);
        var first = await test.SaveAsync(transfer);
        Assert.Equal(ObservationResult.Recorded, first.Result);
        Assert.Equal(expected, first.Review);

        async Task CheckOriginalAsync()
        {
            await test.RunAsync(async db =>
            {
                var saved = await db.Set<PaymentRequestRow>().SingleAsync();
                Assert.Equal(request.Id, saved.Id);
                Assert.Equal(created, saved.CreatedAt);
                var row = await db.Set<BankTransactionRow>().SingleAsync();
                Assert.Equal(first.Id, row.Id);
                Assert.Equal(request.Id, row.PaymentRequestId);
                Assert.Equal(expected, row.Review);
                Assert.Equal(transfer, row.Observation());
                Assert.Equal(observed, row.ObservedAt);
                Assert.Equal(deposit.ToDomain(), (await db.Set<RentalDepositRow>().SingleAsync()).ToDomain());
                Assert.Equal(RentalRequestStatus.Accepted, (await db.Set<RentalRequestRow>().SingleAsync()).Status);
                return true;
            });
            Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(test));
        }

        await CheckOriginalAsync();
        fixture.Clock.Now = observed.AddHours(1);
        var replay = await test.SaveAsync(transfer with { OccurredAt = occurred.ToOffset(TimeSpan.FromHours(7)) });
        Assert.Equal(first with { Result = ObservationResult.Replay }, replay);
        await CheckOriginalAsync();
        var conflict = await test.SaveAsync(transfer with { OccurredAt = occurred.AddTicks(1) });
        Assert.Equal(new Observation(first.Id, ObservationResult.Conflict, TransferReview.Mismatch), conflict);
        await CheckOriginalAsync();
    }
}
