using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Early_end_proposal_and_history_require_a_distinct_final_document_id_and_object_key()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var session = contract.Session!;
        var final = session.FinalDocument!;
        var proposal = Proposal();

        RentalContract Restore(SigningDocument document, EarlyEndAgreement[] history)
        {
            var completed = SigningSession.Restore(session.Id, session.Original, session.OpenedAt,
                SigningStage.Completed, session.FirstIssueAt, session.Signatures, document);
            return RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
                contract.DocumentIssueAt, contract.DocumentIssueEscalated, completed,
                contract.Appendices, contract.Occupants, earlyEnds: history);
        }

        var created = Restore(final, []).ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var agreement = Assert.IsType<EarlyEndAgreement>(created.Agreement);
        Assert.Equal(agreement, Assert.Single(Restore(final, [agreement]).EarlyEnds));

        foreach (var duplicate in new[]
        {
            final with { Id = session.Original.Id },
            final with { ObjectKey = session.Original.ObjectKey }
        })
        {
            var invalid = Restore(duplicate, []);
            Assert.Equal(EarlyEndOutcome.Conflict, invalid.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Outcome);
            Assert.Empty(invalid.EarlyEnds);
            Assert.Throws<ContractHistoryMismatchException>(() => Restore(duplicate, [agreement]));
        }
    }

    [Fact]
    public async Task Early_end_read_requires_a_current_party_and_matching_signing_deadline_without_saving()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        var created = await service.ProposeAsync(f.Id, f.Tenant, proposal);
        var agreement = Assert.IsType<EarlyEndAgreement>(created.Agreement);
        var found = new EarlyEndResult(EarlyEndOutcome.Found, agreement);
        var unavailable = new EarlyEndResult(EarlyEndOutcome.Unavailable);
        var store = await ContractStoreFixture.FromAsync(f);
        var saves = f.Saves;

        Assert.Equal(found, await service.GetAsync(f.Id, f.Tenant, proposal.ProposalId));
        Assert.Equal(found, await service.GetAsync(f.Id, f.Landlord, proposal.ProposalId));
        Assert.Equal(unavailable, await service.GetAsync(f.Id, f.Other, proposal.ProposalId));
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = true;
        Assert.Equal(unavailable, await service.GetAsync(f.Id, f.Tenant, proposal.ProposalId));
        Assert.Equal(unavailable, await service.GetAsync(f.Id, f.Landlord, proposal.ProposalId));
        Assert.Equal(agreement, Assert.Single(f.Contract!.EarlyEnds));
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        Assert.Equal(found, await service.GetAsync(f.Id, f.Tenant, proposal.ProposalId));
        Assert.Equal(found, await service.GetAsync(f.Id, f.Landlord, proposal.ProposalId));
        Assert.Equal(saves, f.Saves);
    }

    [Fact]
    public async Task Early_end_proposal_and_decision_wait_for_matching_signing_deadline_without_changes_or_saves()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        var contract = f.Contract!;
        var original = contract.Terms;
        var unavailable = new EarlyEndResult(EarlyEndOutcome.Unavailable);
        var store = await ContractStoreFixture.FromAsync(f);
        var saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Equal(unavailable, await service.ProposeAsync(f.Id, f.Tenant, proposal));
        Assert.Empty(contract.EarlyEnds);
        Assert.Equal(original, contract.Terms);
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        var created = await service.ProposeAsync(f.Id, f.Tenant, proposal);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Equal(created.Agreement, Assert.Single(contract.EarlyEnds));
        Assert.Equal(saves + 1, f.Saves);
        var first = await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, true);
        var pending = Assert.IsType<EarlyEndAgreement>(first.Agreement);
        Assert.Equal(EarlyEndStatus.Pending, pending.Status);
        Assert.NotNull(pending.TenantConfirmedAt);
        saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Equal(unavailable, await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, true));
        Assert.Equal(pending, Assert.Single(contract.EarlyEnds));
        Assert.Equal(original, contract.Terms);
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        var agreed = await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, true);
        Assert.Equal(EarlyEndOutcome.Found, agreed.Outcome);
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        Assert.Equal(agreed.Agreement, Assert.Single(contract.EarlyEnds));
        Assert.Equal(original with { EndDate = proposal.EndDate }, contract.Terms);
        Assert.Equal(saves + 1, f.Saves);
    }
}
