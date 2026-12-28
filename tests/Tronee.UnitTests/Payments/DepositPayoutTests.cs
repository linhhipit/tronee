using Tronee.Api.Features.Payments.Domain;
using static Tronee.Api.Features.Payments.Domain.PayoutChange;
using static Tronee.Api.Features.Payments.Domain.PayoutStatus;

namespace Tronee.UnitTests.Payments;

public sealed class DepositPayoutTests
{
    private readonly Guid deposit = Guid.NewGuid();
    private readonly Guid proposal = Guid.NewGuid();
    private readonly ApprovedPayout tenant = new(Guid.NewGuid(), Guid.NewGuid(), 4_500_000);
    private readonly ApprovedPayout landlord = new(Guid.NewGuid(), Guid.NewGuid(), 500_000);

    [Fact]
    public void ExactlyReservedSplitIsAccepted()
    {
        Assert.NotNull(DepositPayoutReconciliation.Open(deposit, proposal, 5_000_000, [tenant, landlord], false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, 4_999_999, [tenant, landlord], false));
    }

    private DepositPayoutReconciliation Split() =>
        DepositPayoutReconciliation.Open(deposit, proposal, 5_000_000, [tenant, landlord], false)!;

    private PayoutAttempt Attempt(ApprovedPayout part) => new(deposit, proposal, part, Guid.NewGuid());

    [Fact]
    public void Pay10BothRecipientsGetFullAmountsAndFeesRemainSeparate()
    {
        var ledger = Split();
        var a = Attempt(tenant);
        var b = Attempt(landlord);
        Assert.Equal(Applied, ledger.RecordAttempt(a, false));
        Assert.Equal(Applied, ledger.RecordAttempt(b, false));
        Assert.Equal(Applied, ledger.Observe(b, Succeeded, 700, false));
        Assert.False(ledger.AllocationComplete);
        Assert.Equal(500_000, ledger.Paid);
        Assert.Equal(Replay, ledger.Observe(b, Succeeded, 700, false));
        Assert.Equal(Invalid, ledger.RecordAttempt(Attempt(landlord), false));
        Assert.Equal(Applied, ledger.Observe(a, Succeeded, 1_200, false));
        Assert.True(ledger.AllocationComplete);
        Assert.Equal(5_000_000, ledger.Paid);
        Assert.Equal(2, ledger.Attempts.Count);
        Assert.Contains(new PayoutObservation(a, Succeeded, 1_200), ledger.Attempts);
        Assert.Contains(new PayoutObservation(b, Succeeded, 700), ledger.Attempts);
    }

    [Fact]
    public void Pay11TimeoutRequiresOldKeyAndConfirmedFailureAllowsOnlySameApprovedShare()
    {
        var ledger = Split();
        var first = Attempt(tenant);
        var retry = Attempt(tenant);
        Assert.Equal(Applied, ledger.RecordAttempt(first, false));
        Assert.Equal(Replay, ledger.RecordAttempt(first, false));
        Assert.Equal(Invalid, ledger.RecordAttempt(retry, false));
        Assert.Equal(Applied, ledger.Observe(first, Unknown, null, false));
        Assert.Equal(Invalid, ledger.Observe(retry, Succeeded, 10, false));
        Assert.Equal(Invalid, ledger.RecordAttempt(retry, false));
        Assert.Equal(new PayoutObservation(first, Unknown, null), Assert.Single(ledger.Attempts));
        Assert.Equal(Applied, ledger.Observe(first, Failed, null, false));
        Assert.Equal(Replay, ledger.RecordAttempt(first, false));
        Assert.Equal(Invalid, ledger.RecordAttempt(Attempt(tenant with { Amount = 4_499_999 }), false));
        Assert.Equal(Applied, ledger.RecordAttempt(retry, false));
        Assert.Equal(Applied, ledger.Observe(first, Failed, 300, false));
        Assert.Equal(Replay, ledger.Observe(first, Failed, null, false));
        Assert.Equal(Invalid, ledger.RecordAttempt(Attempt(tenant), false));
        Assert.Equal(0, ledger.Paid);
        Assert.Equal(Applied, ledger.Observe(retry, Succeeded, 0, false));
        Assert.Equal(4_500_000, ledger.Paid);
        Assert.Contains(new PayoutObservation(first, Failed, 300), ledger.Attempts);
        Assert.Contains(new PayoutObservation(retry, Succeeded, 0), ledger.Attempts);
        Assert.False(ledger.AllocationComplete);
    }

    [Fact]
    public void InvalidScopeAndDuplicatePartsOrRecipientsCannotOpen()
    {
        Assert.Null(DepositPayoutReconciliation.Open(Guid.Empty, proposal, 1, [tenant with { Amount = 1 }], false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, Guid.Empty, 500_000, [landlord], false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, 1, null, false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, 0, [], false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, 5_000_001, [tenant, landlord], false));
        foreach (var part in new[]
        {
            tenant with { PartId = Guid.Empty }, tenant with { RecipientId = Guid.Empty },
            tenant with { PartId = landlord.PartId }, tenant with { RecipientId = landlord.RecipientId }
        })
            Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, 5_000_000, [part, landlord], false));
    }

    [Fact]
    public void MoneyBoundsAndInvalidReportsLeaveNoPartialResult()
    {
        const decimal max = 999_999_999_999.99m;
        foreach (var amount in new[] { decimal.MinValue, -1, 0, 0.001m, max + 0.01m, decimal.MaxValue })
            Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, amount, [tenant with { Amount = amount }], false));
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, max,
            [tenant with { Amount = max }, landlord with { Amount = decimal.MaxValue }], false));
        var ledger = Split();
        var a = Attempt(tenant);
        Assert.Equal(Applied, ledger.RecordAttempt(a, false));
        foreach (var fee in new[] { decimal.MinValue, -1, 0.001m, max + 0.01m, decimal.MaxValue })
            Assert.Equal(Invalid, ledger.Observe(a, Succeeded, fee, false));
        Assert.Equal(Invalid, ledger.Observe(a, (PayoutStatus)999, 0, false));
        Assert.Equal(new PayoutObservation(a, Pending, null), Assert.Single(ledger.Attempts));
        Assert.Equal(Applied, ledger.Observe(a, Succeeded, max, false));
        Assert.Equal(tenant.Amount, ledger.Paid);
    }

    [Fact]
    public void SeparateReservedAllocationCompletesOnlyItsOwnPartsAndSnapshotsInput()
    {
        foreach (var amount in new[] { 0.01m, 999_999_999_999.99m })
        {
            ApprovedPayout[] parts = [tenant with { Amount = amount }];
            var a = Attempt(parts[0]);
            var ledger = DepositPayoutReconciliation.Open(deposit, proposal, amount, parts, false)!;
            parts[0] = landlord;
            Assert.Equal(Applied, ledger.RecordAttempt(a, false));
            Assert.Equal(Applied, ledger.Observe(a, Succeeded, null, false));
            Assert.True(ledger.AllocationComplete);
            Assert.Equal(amount, ledger.Paid);
            Assert.Null(Assert.Single(ledger.Attempts).Fee);
        }
    }

    [Fact]
    public void WrongBindingsAreRejectedAndReuseOfKnownKeyFreezesAllParts()
    {
        var a = Attempt(tenant);
        foreach (var wrong in new[]
        {
            a with { DepositId = Guid.NewGuid() }, a with { ProposalId = Guid.NewGuid() },
            a with { Part = tenant with { PartId = Guid.NewGuid() } },
            a with { Part = tenant with { RecipientId = Guid.NewGuid() } },
            a with { Part = tenant with { Amount = tenant.Amount + 0.01m } }
        })
        {
            var ledger = Split();
            Assert.Equal(Invalid, ledger.RecordAttempt(a with { AttemptId = Guid.Empty }, false));
            Assert.Equal(Invalid, ledger.RecordAttempt(wrong, false));
            Assert.Empty(ledger.Attempts);
            Assert.Equal(Applied, ledger.RecordAttempt(a, false));
            Assert.Equal(Conflict, ledger.Observe(wrong, Succeeded, null, false));
            Assert.True(ledger.RequiresReview);
            Assert.Equal(Blocked, ledger.RecordAttempt(Attempt(landlord), false));
            Assert.Equal(Blocked, ledger.Observe(a, Succeeded, null, false));
            Assert.Equal(0, ledger.Paid);
        }
        var split = Split();
        Assert.Equal(Applied, split.RecordAttempt(a, false));
        Assert.Equal(Conflict, split.RecordAttempt(a with { Part = landlord }, false));
        Assert.True(split.RequiresReview);
    }

    [Fact]
    public void ContradictoryFeeOrFinalOutcomePreservesOriginalAndSuspendsCompletion()
    {
        foreach (var status in new[] { Succeeded, Failed })
        {
            var ledger = DepositPayoutReconciliation.Open(deposit, proposal, tenant.Amount, [tenant], false)!;
            var a = Attempt(tenant);
            Assert.Equal(Applied, ledger.RecordAttempt(a, false));
            Assert.Equal(Applied, ledger.Observe(a, Unknown, 10, false));
            Assert.Equal(Applied, ledger.Observe(a, Succeeded, null, false));
            Assert.Equal(Replay, ledger.Observe(a, Unknown, 10, false));
            Assert.True(ledger.AllocationComplete);
            Assert.Equal(Conflict, ledger.Observe(a, status, status == Failed ? 10 : 11, false));
            Assert.False(ledger.AllocationComplete);
            Assert.Equal(new PayoutObservation(a, Succeeded, 10), Assert.Single(ledger.Attempts));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay11LateSuccessAfterFailureFreezesAllocationWithoutDoubleCounting(bool retrySucceeded)
    {
        var ledger = Split();
        var first = Attempt(tenant);
        var retry = Attempt(tenant);
        var other = Attempt(landlord);
        var retryStatus = retrySucceeded ? Succeeded : Pending;
        Assert.Equal(Applied, ledger.RecordAttempt(first, false));
        Assert.Equal(Applied, ledger.Observe(first, Failed, 300, false));
        Assert.Equal(Applied, ledger.RecordAttempt(retry, false));
        Assert.Equal(Applied, ledger.Observe(retry, retryStatus, 700, false));
        Assert.Equal(Applied, ledger.RecordAttempt(other, false));
        Assert.Equal(Applied, ledger.Observe(other, Succeeded, null, false));
        Assert.Equal(retrySucceeded, ledger.AllocationComplete);
        Assert.False(ledger.RequiresReview);

        Assert.Equal(Conflict, ledger.Observe(first, Succeeded, 300, false));
        Assert.True(ledger.RequiresReview);
        Assert.False(ledger.AllocationComplete);
        Assert.Equal(Blocked, ledger.RecordAttempt(Attempt(landlord), false));
        Assert.Equal(Blocked, ledger.Observe(other, Succeeded, 100, false));
        Assert.Equal(Blocked, ledger.Observe(retry, Succeeded, 700, false));
        Assert.Equal(retrySucceeded ? 5_000_000 : 500_000, ledger.Paid);
        Assert.Equal(3, ledger.Attempts.Count);
        Assert.Contains(new PayoutObservation(first, Failed, 300), ledger.Attempts);
        Assert.Contains(new PayoutObservation(retry, retryStatus, 700), ledger.Attempts);
        Assert.Contains(new PayoutObservation(other, Succeeded, null), ledger.Attempts);
    }

    [Fact]
    public void PayoutStringsExposeOnlyTypeNames()
    {
        var attempt = Attempt(tenant);
        var observation = new PayoutObservation(attempt, Succeeded, 700);
        Assert.Equal(nameof(ApprovedPayout), tenant.ToString());
        Assert.Equal(nameof(PayoutAttempt), attempt.ToString());
        Assert.Equal(nameof(PayoutObservation), observation.ToString());
    }

    [Fact]
    public void Pay07BStopsEvenReplayOrLateFeeWhileBlocked()
    {
        Assert.Null(DepositPayoutReconciliation.Open(deposit, proposal, tenant.Amount, [tenant], true));
        var ledger = Split();
        var a = Attempt(tenant);
        Assert.Equal(Blocked, ledger.RecordAttempt(a, true));
        Assert.Empty(ledger.Attempts);
        Assert.Equal(Applied, ledger.RecordAttempt(a, false));
        Assert.Equal(Blocked, ledger.RecordAttempt(a, true));
        Assert.Equal(Blocked, ledger.Observe(a, Succeeded, 10, true));
        Assert.Equal(Applied, ledger.Observe(a, Failed, null, false));
        Assert.Equal(Blocked, ledger.RecordAttempt(Attempt(tenant), true));
        Assert.Equal(Blocked, ledger.Observe(a, Failed, 10, true));
        Assert.Equal(new PayoutObservation(a, Failed, null), Assert.Single(ledger.Attempts));
    }
}
