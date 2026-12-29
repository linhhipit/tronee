using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class HandoverApprovalTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Payout_dispute_blocks_the_next_part_but_preserves_the_sent_attempt(bool landlordDisputes)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var ledger = Assert.IsType<DepositPayoutReconciliation>(DepositPayoutReconciliation.OpenForContract(
            f.Input.DepositId, id, f.Input.DepositAmount, parts, financiallyBlocked: false));
        var sent = new PayoutAttempt(f.Input.DepositId, id, parts[0], Guid.NewGuid());
        var next = new PayoutAttempt(f.Input.DepositId, id, parts[1], Guid.NewGuid());
        Assert.Equal(PayoutChange.Applied, await RecordLockedAsync(f, ledger, sent));

        var actor = landlordDisputes ? f.Landlord : f.Tenant;
        var disputed = Assert.IsType<HandoverView>(await service.DisputeAsync(f.Id, id, actor, "Incorrect deduction"));
        Assert.Equal(SettlementStage.Disputed, disputed.Settlement);
        Assert.Equal(RentalContractStatus.Completed, disputed.ContractStatus);
        Assert.Equal(PayoutChange.Blocked, ledger.RecordAttempt(next, financiallyBlocked: false));
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, ledger, next));
        Assert.Equal(PayoutChange.Replay, await RecordLockedAsync(f, ledger, sent));
        Assert.Equal(new PayoutObservation(sent, PayoutStatus.Pending, null), Assert.Single(ledger.Attempts));

        var observed = await f.Transactions.TransactLockedAsync(f.Id, (_, _) =>
            Task.FromResult(ledger.Observe(sent, PayoutStatus.Succeeded, 300m, financiallyBlocked: false)),
            CancellationToken.None);
        Assert.Equal(PayoutChange.Applied, observed);
        Assert.Equal(sent.Part.Amount, ledger.Paid);
        Assert.False(ledger.AllocationComplete);
        Assert.False(ledger.RequiresReview);
        Assert.Equal(PayoutChange.Blocked, await RecordLockedAsync(f, ledger, next));

        var view = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
        Assert.Equal(id, view.ProposalId);
        Assert.Equal(SettlementStage.Disputed, view.Settlement);
        Assert.Equal(RentalContractStatus.Completed, view.ContractStatus);
        Assert.Null(f.Contract!.CurrentProposal!.ReconciledReference);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Contract_rejects_a_matching_attempt_on_another_deposit_or_proposal(bool differentDeposit)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var parts = await StartSplitPayoutAsync(f, service, id);
        var depositId = differentDeposit ? Guid.NewGuid() : f.Input.DepositId;
        var proposalId = differentDeposit ? id : Guid.NewGuid();
        var other = Assert.IsType<DepositPayoutReconciliation>(DepositPayoutReconciliation.OpenForContract(
            depositId, proposalId, f.Input.DepositAmount, parts, financiallyBlocked: false));
        var attempt = new PayoutAttempt(depositId, proposalId, parts[0], Guid.NewGuid());

        Assert.Equal(PayoutChange.Invalid, await RecordLockedAsync(f, other, attempt));
        Assert.Empty(other.Attempts);
        Assert.False(other.RequiresReview);
    }

    private static async Task<ApprovedPayout[]> StartSplitPayoutAsync(ContractFixture f,
        ContractHandoverService service, Guid id)
    {
        var view = Assert.IsType<HandoverView>(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(SettlementStage.Processing, view.Settlement);
        var request = Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Equal(f.Input.DepositId, request.DepositId);
        Assert.Equal(id, request.ProposalId);
        var parts = request.Allocations.Select(a => new ApprovedPayout(Guid.NewGuid(), a.RecipientUserId, a.Amount))
            .ToArray();
        Assert.Equal(2, parts.Length);
        return parts;
    }

    private static ValueTask<PayoutChange> RecordLockedAsync(ContractFixture f,
        DepositPayoutReconciliation ledger, PayoutAttempt attempt) =>
        f.Transactions.TransactLockedAsync(f.Id, (tx, _) => Task.FromResult(
            ledger.RecordContractAttempt(Assert.IsType<RentalContract>(tx.Contract), attempt, financiallyBlocked: false)),
            CancellationToken.None, unavailable: PayoutChange.Conflict);
}
