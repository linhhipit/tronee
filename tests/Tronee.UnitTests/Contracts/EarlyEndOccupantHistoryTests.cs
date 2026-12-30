using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_restore_rejects_a_pending_proposal_after_confirmation_of_move_in_on_the_new_end()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        var pending = contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Agreement!;
        var occupant = await ConfirmFutureMoveIn(f, proposal.EndDate);

        Assert.Equal(EarlyEndStatus.Pending, pending.Status);
        Assert.Equal(pending, Assert.Single(RestoreSequence(contract, pending).EarlyEnds));
        var late = pending with { ProposedAt = occupant.CreatedAt.AddMinutes(1) };
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, late));
    }

    [Fact]
    public async Task EarlyEnd_restore_rejects_approval_after_confirmation_of_move_in_beyond_the_new_end()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Outcome);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var pending = contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, f.Clock.Now).Agreement!;
        var occupant = await ConfirmFutureMoveIn(f, proposal.EndDate.AddDays(1));

        Assert.Equal(EarlyEndStatus.Pending, pending.Status);
        Assert.Equal(pending, Assert.Single(RestoreSequence(contract, pending).EarlyEnds));
        var late = pending with { LandlordConfirmedAt = occupant.CreatedAt.AddMinutes(1) };
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, late));
    }

    [Fact]
    public async Task EarlyEnd_restore_preserves_a_decline_after_move_in_confirmation_and_an_earlier_approval()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var original = contract.Terms;
        var proposal = Proposal();
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Outcome);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var confirmedAt = f.Clock.Now;
        contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, confirmedAt);
        var occupant = await ConfirmFutureMoveIn(f, proposal.EndDate);
        var declinedAt = occupant.CreatedAt.AddMinutes(1);
        var declined = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, false, declinedAt).Agreement!;

        var restored = RestoreSequence(contract, declined);
        var history = Assert.Single(restored.EarlyEnds);
        Assert.Equal(EarlyEndStatus.Declined, history.Status);
        Assert.Equal(confirmedAt, history.LandlordConfirmedAt);
        Assert.Equal(f.Tenant, history.DeclinedBy);
        Assert.Equal(declinedAt, history.DeclinedAt);
        Assert.Equal(declined, history);
        Assert.Equal(original, restored.Terms);
        Assert.Equal(occupant, Assert.Single(restored.Occupants));
    }

    [Fact]
    public async Task EarlyEnd_restore_rejects_a_proposal_between_appendix_creation_and_application()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, Proposal(), f.Clock.Now).Outcome);
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var appendices = Appendices(f);
        var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, new(2027, 2, 1), new(MonthlyRent: 4_000_000m)))!;
        var beforeSigning = f.Clock.Now.AddMinutes(1);
        f.Clock.Now = f.Clock.Now.AddHours(1);
        await SignAll(f, appendices, appendix);
        f.Clock.Now = new(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);

        var superseded = Assert.Single(contract.EarlyEnds);
        Assert.Equal(appendix.Id, superseded.SupersededByAppendixId);
        Assert.Equal(0, superseded.AppliedCount);
        Assert.Equal(superseded, Assert.Single(RestoreSequence(contract, superseded).EarlyEnds));
        var late = superseded with { ProposedAt = beforeSigning };
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, late));
    }

    private static async Task<ContractOccupant> ConfirmFutureMoveIn(ContractFixture f, DateOnly moveIn)
    {
        var occupants = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupants.InviteAsync(f.Id, f.Tenant, f.Other, moveIn))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var occupant = await occupants.ConfirmAsync(f.Id, invite.Id, f.Other);
        Assert.NotNull(occupant);
        Assert.Equal(f.Clock.Now, occupant.CreatedAt);
        Assert.Equal(moveIn, occupant.MoveInDate);
        return occupant;
    }
}
