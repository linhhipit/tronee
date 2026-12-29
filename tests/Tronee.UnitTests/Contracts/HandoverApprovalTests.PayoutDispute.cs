using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class HandoverApprovalTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Payout_dispute_keeps_contract_completed_until_full_reconciliation(bool landlordDisputes)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var actor = landlordDisputes ? f.Landlord : f.Tenant;
        var otherParty = landlordDisputes ? f.Tenant : f.Landlord;
        AssertStage(SettlementStage.Processing, await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(id, Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>()).ProposalId);
        var events = f.Events.ToArray();

        Assert.Null(await service.DisputeAsync(f.Id, id, Guid.NewGuid()));
        Assert.Null(await service.DisputeAsync(f.Id, Guid.NewGuid(), actor));
        AssertStage(SettlementStage.Processing, await service.EvaluateAsync(f.Id));

        AssertStage(SettlementStage.Disputed, await service.DisputeAsync(f.Id, id, actor));
        AssertStage(SettlementStage.Disputed, await service.DisputeAsync(f.Id, id, actor));
        Assert.Equal(actor, f.Contract!.CurrentProposal!.DisputedBy);
        Assert.Null(await service.ApproveAsync(f.Id, id, otherParty));
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, f.Input.DepositAmount)], []));
        AssertStage(SettlementStage.Disputed, await service.EvaluateAsync(f.Id));
        AssertStage(SettlementStage.Disputed, await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(events, f.Events);

        var source = SplitEvidence(f, id);
        var full = source.Evidence!;
        source.Evidence = full with { Parts = [full.Parts[0]] };
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(1, source.Reads);
        Assert.Null(f.Contract!.CurrentProposal!.ReconciledReference);
        AssertStage(SettlementStage.Disputed, await service.EvaluateAsync(f.Id));
        AssertStage(SettlementStage.Disputed, await service.StartSimulatedPayoutAsync(f.Id, id));

        source.Evidence = full;
        AssertStage(SettlementStage.Completed, await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(full.AggregateReference, f.Contract!.CurrentProposal!.ReconciledReference);
        Assert.Null(await service.DisputeAsync(f.Id, id, otherParty));
        AssertStage(SettlementStage.Completed, await service.EvaluateAsync(f.Id));
        AssertStage(SettlementStage.Completed, await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(events, f.Events);

        void AssertStage(SettlementStage expected, HandoverView? result)
        {
            var view = Assert.IsType<HandoverView>(result);
            Assert.Equal(id, view.ProposalId);
            Assert.Equal(RentalContractStatus.Completed, view.ContractStatus);
            Assert.Equal(expected, view.Settlement);
        }
    }
}
