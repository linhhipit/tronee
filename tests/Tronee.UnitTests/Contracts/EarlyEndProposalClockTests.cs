using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task ProposeEarlyEnd_allows_a_proposal_from_the_last_original_signature()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = RestoreForEarlyEnd(f, "at deadline", []);
        var signedAt = contract.Session!.Signatures.Max(x => x.SignedAt);
        var proposal = Proposal();

        var blocked = contract.ProposeEarlyEnd(f.Tenant, proposal, signedAt.AddMicroseconds(-1));
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Conflict), blocked);
        Assert.Empty(contract.EarlyEnds);

        var created = contract.ProposeEarlyEnd(f.Tenant, proposal, signedAt);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var pending = Assert.Single(contract.EarlyEnds);
        Assert.Equal(pending, created.Agreement);
        Assert.Equal(proposal, pending.Proposal);
        Assert.Equal(signedAt, pending.ProposedAt);
        Assert.Equal(EarlyEndStatus.Pending, pending.Status);
    }

    [Fact]
    public async Task ProposeEarlyEnd_allows_a_replacement_from_the_previous_decline()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var first = Proposal();
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, first, f.Clock.Now).Outcome);
        var declinedAt = f.Clock.Now.AddHours(1);
        var decision = contract.DecideEarlyEnd(f.Landlord, first.ProposalId, false, declinedAt);
        var declined = Assert.IsType<EarlyEndAgreement>(decision.Agreement);
        Assert.Equal(EarlyEndStatus.Declined, declined.Status);
        Assert.Equal(declinedAt, declined.DeclinedAt);

        var next = Proposal();
        var blocked = contract.ProposeEarlyEnd(f.Tenant, next, declinedAt.AddMicroseconds(-1));
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Conflict), blocked);
        Assert.Equal(declined, Assert.Single(contract.EarlyEnds));

        var created = contract.ProposeEarlyEnd(f.Tenant, next, declinedAt);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Contains(declined, contract.EarlyEnds);
        var pending = Assert.Single(contract.EarlyEnds, x => x.Status == EarlyEndStatus.Pending);
        Assert.Equal(pending, created.Agreement);
        Assert.Equal(next, pending.Proposal);
        Assert.Equal(declinedAt, pending.ProposedAt);
    }
}
