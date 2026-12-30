using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyEnd_restore_checks_later_effective_appendices_at_proposal_and_final_confirmation(bool agreed)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        var proposedAt = f.Clock.Now.AddHours(1);
        var confirmedAt = proposedAt.AddHours(2);
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, proposedAt).Outcome);
        if (agreed)
        {
            contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, true, proposedAt.AddHours(1));
            var decision = contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, confirmedAt);
            Assert.Equal(EarlyEndStatus.Agreed, decision.Agreement!.Status);
        }

        var appendices = Appendices(f);
        f.Clock.Now = confirmedAt.AddHours(1);
        var first = (await appendices.CreateAsync(f.Id, f.Landlord, new(2027, 2, 1), new(MonthlyRent: 4_000_000m)))!;
        await SignAll(f, appendices, first);
        f.Clock.Now = f.Clock.Now.AddHours(1);
        var second = (await appendices.CreateAsync(f.Id, f.Landlord, new(2027, 3, 1), new(Rules: "Quiet hours")))!;
        await SignAll(f, appendices, second);
        f.Clock.Now = new(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        await appendices.ApplyDueAsync(f.Id);

        var applied = contract.Appendices.ToArray();
        Assert.Collection(applied,
            next => Assert.Equal(AppendixStatus.Applied, next.Status),
            later => Assert.Equal(AppendixStatus.Applied, later.Status));
        var entry = Assert.Single(contract.EarlyEnds);
        Assert.Equal(0, entry.AppliedCount);
        var restored = RestoreSequence(contract, entry);
        Assert.Equal(entry, Assert.Single(restored.EarlyEnds));
        Assert.Equal(contract.Terms, restored.Terms);
        if (!agreed)
        {
            Assert.Equal(first.Id, entry.SupersededByAppendixId);
            Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract,
                entry with { SupersededByAppendixId = second.Id }));
        }

        // Only the later-effective appendix existed before the proposal or the final approval.
        var original = applied[1];
        var createdAt = (agreed ? confirmedAt : proposedAt).AddMinutes(-1);
        var early = new ContractAppendix(original.Id, original.CreatedBy, original.BeforeTenant,
            original.EffectiveDate, original.Changes, original.Previous, createdAt);
        early.Restore(original.Status, original.Signing, original.Signatures, original.FinalDocument);
        Assert.Throws<ContractHistoryMismatchException>(() => RentalContract.Restore(contract.Source,
            contract.PrimaryTenantUserId, contract.Terms, contract.Status, contract.DocumentIssueAt,
            contract.DocumentIssueEscalated, contract.Session, [applied[0], early], contract.Occupants, earlyEnds: [entry]));
    }
}
