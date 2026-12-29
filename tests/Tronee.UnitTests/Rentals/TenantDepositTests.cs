using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class TenantDepositTests
{
    [Theory]
    [InlineData("PendingPayment", false, -1, "PaymentUnavailable")]
    [InlineData("PendingPayment", false, 0, "DeadlineReached")]
    [InlineData("PendingPayment", true, -1, "AwaitResolution")]
    [InlineData("PendingPayment", true, 0, "AwaitResolution")]
    [InlineData("PendingPayment", true, 1, "AwaitResolution")]
    [InlineData("Held", true, 1, "ViewContract")]
    [InlineData("Cancelled", false, -1, "None")]
    [InlineData("Expired", false, 1, "None")]
    [InlineData("Settled", true, 1, "None")]
    public void DepositActionsNeverInferPaymentFromSignalsOrTime(string status, bool signal, int ticks, string action)
    {
        var deadline = DateTimeOffset.UnixEpoch;
        Assert.Equal(action, TenantDeposit.ActionFor(Enum.Parse<RentalDepositStatus>(status), signal, deadline, deadline.AddTicks(ticks)));
    }
}
