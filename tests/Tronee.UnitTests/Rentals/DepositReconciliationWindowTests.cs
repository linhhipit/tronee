using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class DepositReconciliationWindowTests
{
    private static readonly DateTimeOffset Deadline = new(9999, 12, 31, 23, 0, 0, TimeSpan.Zero);
    private readonly RentalFixture fixture = new();

    [Fact]
    public async Task Rent11_MaxValueDoesNotEndAnUnresolvedWindowEarly()
    {
        var id = await AcceptWithFinalHourDeadlineAsync();
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Unresolved.Add(id);
        fixture.Clock.Now = DateTimeOffset.MaxValue;

        Assert.Equal(RentalOutcome.VerifyingPayment, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Equal(RentalDepositStatus.PendingPayment, fixture.Deposits[id].Status);
        Assert.Equal(Deadline, fixture.Deposits[id].PaymentDeadlineAt);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent11_ConclusiveNegativeResultCanExpireAtFinalHourDeadline()
    {
        var id = await AcceptWithFinalHourDeadlineAsync();
        fixture.Clock.Now = Deadline;

        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(RentalRequestStatus.Expired, fixture.Requests[id].Status);
        Assert.Equal(RentalDepositStatus.Expired, fixture.Deposits[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent10_OnTimeReceiptVerifiedAtMaxValueIsStillWithinTwoHours()
    {
        var id = await AcceptWithFinalHourDeadlineAsync();
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Clock.Now = DateTimeOffset.MaxValue;
        var receipt = fixture.Pay(id, receivedAt: Deadline);

        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        Assert.Equal(RentalDepositStatus.Held, fixture.Deposits[id].Status);
        Assert.Equal(Deadline, fixture.Deposits[id].PaymentDeadlineAt);
        Assert.Equal(receipt, fixture.AcceptedTransactions[id]);
        Assert.Equal(id, Assert.Single(fixture.Jobs.Values).RentalRequestId);
        Assert.Empty(fixture.Exceptions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Rent11_UnresolvedTransferExpiresAtOrAfterTwoHours(int ticks)
    {
        var id = await fixture.AcceptNewAsync();
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Unresolved.Add(id);
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt.AddHours(2).AddTicks(ticks);

        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Empty(fixture.Jobs);
    }

    private async Task<Guid> AcceptWithFinalHourDeadlineAsync()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Deposits[id] = RentalDeposit.Open(id, Deadline.AddHours(-24));
        return id;
    }
}
