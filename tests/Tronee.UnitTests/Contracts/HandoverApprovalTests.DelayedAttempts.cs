using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class HandoverApprovalTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispute_blocks_the_first_attempt_on_each_reopened_ledger(bool landlordDisputes)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var actor = landlordDisputes ? f.Landlord : f.Tenant;
        var disputed = Assert.IsType<HandoverView>(await service.DisputeAsync(f.Id, id, actor, "Wrong amount"));
        Assert.Equal(SettlementStage.Disputed, disputed.Settlement);

        foreach (var part in parts)
        {
            var ledger = OpenSplitLedger(f, id, parts);
            var first = new PayoutAttempt(f.Input.DepositId, id, part, Guid.NewGuid());
            Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, ledger, first));
            Assert.Empty(ledger.Attempts);
            Assert.False(ledger.RequiresReview);
        }
    }

    [Fact]
    public async Task Failure_reported_after_dispute_does_not_authorize_a_retry()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var ledger = OpenSplitLedger(f, id, parts);
        var sent = new PayoutAttempt(f.Input.DepositId, id, parts[0], Guid.NewGuid());
        Assert.Equal(PayoutChange.Applied, await RecordLockedAsync(f, ledger, sent));

        var disputed = Assert.IsType<HandoverView>(await service.DisputeAsync(f.Id, id, f.Tenant, "Wrong amount"));
        Assert.Equal(SettlementStage.Disputed, disputed.Settlement);
        var observed = await f.Transactions.TransactLockedAsync(f.Id, (_, _) =>
            Task.FromResult(ledger.Observe(sent, PayoutStatus.Failed, null, financiallyBlocked: false)),
            CancellationToken.None);
        Assert.Equal(PayoutChange.Applied, observed);

        var retry = sent with { AttemptId = Guid.NewGuid() };
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, ledger, retry));
        Assert.Equal(new PayoutObservation(sent, PayoutStatus.Failed, null), Assert.Single(ledger.Attempts));
        Assert.Equal(0m, ledger.Paid);
        Assert.False(ledger.RequiresReview);
        Assert.Null(f.Contract!.CurrentProposal!.ReconciledReference);
    }

    [Fact]
    public async Task Fully_reconciled_proposal_blocks_a_delayed_first_attempt_without_a_dispute()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var source = SplitEvidence(f, id);
        var completed = Assert.IsType<HandoverView>(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(SettlementStage.Completed, completed.Settlement);

        var ledger = OpenSplitLedger(f, id, parts);
        var first = new PayoutAttempt(f.Input.DepositId, id, parts[0], Guid.NewGuid());
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, ledger, first));
        Assert.Empty(ledger.Attempts);
        Assert.Equal(source.Evidence!.AggregateReference, f.Contract!.CurrentProposal!.ReconciledReference);
    }

    [Fact]
    public async Task Matching_total_does_not_authorize_swapped_payout_amounts()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var swapped = new[]
        {
            parts[0] with { Amount = parts[1].Amount },
            parts[1] with { Amount = parts[0].Amount }
        };
        var ledger = OpenSplitLedger(f, id, swapped);
        var first = new PayoutAttempt(f.Input.DepositId, id, swapped[0], Guid.NewGuid());

        Assert.Equal(PayoutChange.Invalid, await RecordLockedAsync(f, ledger, first));
        Assert.Empty(ledger.Attempts);
        Assert.False(ledger.RequiresReview);
    }

    [Fact]
    public async Task A_second_ledger_cannot_resend_an_unresolved_part_or_claim_another_part()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var first = OpenSplitLedger(f, id, parts);
        var reopened = OpenSplitLedger(f, id, parts);
        var sent = new PayoutAttempt(f.Input.DepositId, id, parts[0], Guid.NewGuid());
        var other = new PayoutAttempt(f.Input.DepositId, id, parts[1], Guid.NewGuid());
        Assert.Equal(PayoutChange.Invalid, await RecordLockedAsync(f, reopened, sent with { AttemptId = Guid.Empty }));
        Assert.Equal(PayoutChange.Applied, await RecordLockedAsync(f, first, sent));
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, reopened, sent with { AttemptId = Guid.NewGuid() }));
        Assert.Equal(PayoutChange.Applied, first.Observe(sent, PayoutStatus.Unknown, null, false));
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, reopened, other));
        Assert.Empty(reopened.Attempts);
        Assert.Equal(PayoutChange.Replay, await RecordLockedAsync(f, first, sent));
        Assert.Equal(PayoutChange.Applied, await RecordLockedAsync(f, first, other));
        Assert.Equal(2, first.Attempts.Count);
    }

    private static DepositPayoutReconciliation OpenSplitLedger(ContractFixture f, Guid id, ApprovedPayout[] parts) =>
        Assert.IsType<DepositPayoutReconciliation>(DepositPayoutReconciliation.OpenForContract(
            f.Input.DepositId, id, f.Input.DepositAmount, parts, financiallyBlocked: false));
}
