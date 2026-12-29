using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class SampleDepositCheckoutTests
{
    [Fact]
    public void SampleOpeningRequiresWholeVndAndAnIntactOpenWindow()
    {
        var start = DateTimeOffset.UnixEpoch;
        var deposit = RentalDeposit.Open(Guid.NewGuid(), start);
        var end = deposit.PaymentDeadlineAt;
        Assert.True(SampleDepositFund.CanOpen(deposit, 1, start));
        Assert.True(SampleDepositFund.CanOpen(deposit, 1, end.AddTicks(-1)));
        Assert.False(SampleDepositFund.CanOpen(deposit, 1, end));
        Assert.False(SampleDepositFund.CanOpen(deposit, 1, start.AddTicks(-1)));
        Assert.False(SampleDepositFund.CanOpen(deposit, 0, start));
        Assert.False(SampleDepositFund.CanOpen(deposit, 1.5m, start));
        Assert.False(SampleDepositFund.CanOpen(deposit.Transition(RentalDepositStatus.Held, start), 1, start));
        Assert.False(SampleDepositFund.CanOpen(new(deposit.RentalRequestId, start, end.AddTicks(1),
            RentalDepositStatus.PendingPayment, start), 1, start));
    }
}
