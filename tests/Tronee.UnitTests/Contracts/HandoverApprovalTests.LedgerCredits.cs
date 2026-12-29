using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class HandoverApprovalTests
{
    [Fact]
    public async Task Disputed_split_closes_only_for_credits_matching_both_successful_ledger_attempts()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        Assert.Equal(SettlementStage.Processing, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
        var events = f.Events.ToArray();
        var source = SplitEvidence(f, id);
        var full = source.Evidence!;
        var attempts = full.Parts.Select(p => new PayoutAttempt(f.Input.DepositId, id,
            new ApprovedPayout(p.PartId, p.Approved.RecipientUserId, p.Approved.Amount), p.AttemptId)).ToArray();
        var ledger = Assert.IsType<DepositPayoutReconciliation>(DepositPayoutReconciliation.OpenForContract(
            f.Input.DepositId, id, f.Input.DepositAmount, attempts.Select(a => a.Part).ToArray(), financiallyBlocked: false));
        var adapter = new LedgerPayoutSource(ledger, source);

        await AssertUnsettledAsync(SettlementStage.Processing);
        Assert.Empty(ledger.Attempts);
        foreach (var attempt in attempts)
            Assert.Equal(PayoutChange.Applied, await RecordLockedAsync(f, ledger, attempt));
        await AssertUnsettledAsync(SettlementStage.Processing);

        var dispute = await service.DisputeAsync(f.Id, id, f.Tenant, "Incorrect deduction");
        Assert.Equal(SettlementStage.Disputed, dispute!.Settlement);
        // A bare source cannot bypass the original ledger even with internally consistent receipts.
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        source.Evidence = full with { SimulatedLedgerId = ledger.LedgerId };
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        source.Evidence = full;
        await ObserveSuccessAsync(attempts[0]);
        Assert.Equal(attempts[0].Part.Amount, ledger.Paid);
        await AssertUnsettledAsync(SettlementStage.Disputed);
        await ObserveSuccessAsync(attempts[1]);
        Assert.True(ledger.AllocationComplete);
        Assert.Equal(f.Input.DepositAmount, ledger.Paid);

        var part = full.Parts[1];
        var credit = part.Credit!;
        var attemptId = Guid.NewGuid();
        var partId = Guid.NewGuid();
        source.Evidence = full with
        {
            Parts = [full.Parts[0], part with { AttemptId = attemptId, Credit = credit with { AttemptId = attemptId } }]
        };
        await AssertUnsettledAsync(SettlementStage.Disputed);
        source.Evidence = full with
        {
            Parts = [full.Parts[0], part with { PartId = partId, Credit = credit with { PartId = partId } }]
        };
        await AssertUnsettledAsync(SettlementStage.Disputed);

        source.Evidence = full with { SimulatedLedgerId = Guid.NewGuid() };
        await AssertUnsettledAsync(SettlementStage.Disputed);

        source.Evidence = full with { SimulatedLedgerId = ledger.LedgerId };
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, adapter))!.Settlement);
        Assert.Equal(full.AggregateReference, f.Contract!.CurrentProposal!.ReconciledReference);
        source.Evidence = full;
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, adapter))!.Settlement);
        Assert.Equal(SettlementStage.Completed, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Equal(events, f.Events);
        Assert.Equal(2, ledger.Attempts.Count);
        Assert.Equal(f.Input.DepositAmount, ledger.Paid);

        async Task AssertUnsettledAsync(SettlementStage expected)
        {
            Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, adapter));
            Assert.Null(f.Contract!.CurrentProposal!.ReconciledReference);
            var view = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
            Assert.Equal(RentalContractStatus.Completed, view.ContractStatus);
            Assert.Equal(expected, view.Settlement);
        }

        async Task ObserveSuccessAsync(PayoutAttempt attempt)
        {
            var change = await f.Transactions.TransactLockedAsync(f.Id, (_, _) =>
                Task.FromResult(ledger.Observe(attempt, PayoutStatus.Succeeded, 300m, financiallyBlocked: false)),
                CancellationToken.None);
            Assert.Equal(PayoutChange.Applied, change);
        }
    }
}
