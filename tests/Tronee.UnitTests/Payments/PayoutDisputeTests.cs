using Tronee.Api.Features.Payments.Domain;
using static Tronee.Api.Features.Payments.Domain.PayoutChange;
using static Tronee.Api.Features.Payments.Domain.PayoutStatus;

namespace Tronee.UnitTests.Payments;

public sealed class PayoutDisputeTests
{
    private readonly Guid deposit = Guid.NewGuid();
    private readonly Guid proposal = Guid.NewGuid();
    private readonly ApprovedPayout tenant = new(Guid.NewGuid(), Guid.NewGuid(), 4_500_000);
    private readonly ApprovedPayout landlord = new(Guid.NewGuid(), Guid.NewGuid(), 500_000);

    private DepositPayoutReconciliation Split() =>
        DepositPayoutReconciliation.Open(deposit, proposal, 5_000_000, [tenant, landlord], false)!;

    private PayoutAttempt Attempt(ApprovedPayout part) => new(deposit, proposal, part, Guid.NewGuid());

    [Fact]
    public void Pay27DisputeStopsNewPartsAndRetriesButPreservesReconciliationUnderPay07B()
    {
        foreach (var status in new[] { Succeeded, Unknown, Failed })
        {
            var ledger = Split();
            var sent = Attempt(tenant);
            var unsent = Attempt(landlord);
            Assert.Equal(Applied, ledger.RecordAttempt(sent, false));

            ledger.SuspendNewAttempts();
            ledger.SuspendNewAttempts();

            Assert.Equal(Blocked, ledger.RecordAttempt(unsent, false));
            Assert.Equal(Blocked, ledger.RecordAttempt(sent, true));
            Assert.Equal(Replay, ledger.RecordAttempt(sent, false));
            Assert.Equal(Blocked, ledger.Observe(sent, status, 300, financiallyBlocked: true));
            Assert.Equal(new PayoutObservation(sent, Pending, null), Assert.Single(ledger.Attempts));

            Assert.Equal(Applied, ledger.Observe(sent, status, 300, financiallyBlocked: false));
            Assert.Equal(Replay, ledger.Observe(sent, status, 300, false));
            Assert.Equal(Replay, ledger.RecordAttempt(sent, false));
            Assert.Equal(Blocked, ledger.RecordAttempt(unsent, false));
            if (status == Failed)
                Assert.Equal(Blocked, ledger.RecordAttempt(Attempt(tenant), false));

            Assert.Equal(new PayoutObservation(sent, status, 300), Assert.Single(ledger.Attempts));
            Assert.Equal(status == Succeeded ? tenant.Amount : 0, ledger.Paid);
            Assert.False(ledger.AllocationComplete);
            Assert.False(ledger.RequiresReview);
        }
    }

    [Fact]
    public void Pay27BothPartsSentBeforeDisputeCanStillCompleteAfterLookup()
    {
        var ledger = Split();
        var first = Attempt(tenant);
        var second = Attempt(landlord);
        Assert.Equal(Applied, ledger.RecordAttempt(first, false));
        Assert.Equal(Applied, ledger.RecordAttempt(second, false));

        ledger.SuspendNewAttempts();
        ledger.SuspendNewAttempts();

        Assert.Equal(Applied, ledger.Observe(first, Unknown, null, false));
        Assert.Equal(Applied, ledger.Observe(second, Succeeded, 700, false));
        Assert.Equal(landlord.Amount, ledger.Paid);
        Assert.False(ledger.AllocationComplete);

        Assert.Equal(Applied, ledger.Observe(first, Succeeded, 1_200, false));
        Assert.Equal(Replay, ledger.Observe(second, Succeeded, 700, false));
        Assert.Equal(5_000_000, ledger.Paid);
        Assert.True(ledger.AllocationComplete);
    }
}
