using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    private static EarlyEndTerms Proposal(int day = 15) =>
        new(Guid.NewGuid(), new(2027, 3, day), "Pay the final invoice", "Settle after handover");

    [Theory]
    [InlineData(14, true)]
    [InlineData(15, false)]
    [InlineData(20, false)]
    public async Task EarlyEnd_rechecks_confirmed_move_in_before_changing_end_date(int day, bool allowed)
    {
        var f = new ContractFixture();
        await Activate(f);
        var original = f.Contract!.Terms;
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        await service.ProposeAsync(f.Id, f.Landlord, proposal);
        await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, true);
        var occupants = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupants.InviteAsync(f.Id, f.Tenant, f.Other, new DateOnly(2027, 3, day)))!;
        Assert.NotNull(await occupants.ConfirmAsync(f.Id, invite.Id, f.Other));

        var decision = await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, true);
        Assert.Equal(allowed ? EarlyEndOutcome.Found : EarlyEndOutcome.Conflict, decision.Outcome);
        Assert.Equal(allowed ? proposal.EndDate : original.EndDate, f.Contract.Terms.EndDate);
        if (!allowed)
        {
            var pending = await service.GetAsync(f.Id, f.Tenant, proposal.ProposalId);
            Assert.Equal(EarlyEndStatus.Pending, pending.Agreement!.Status);
            Assert.Null(pending.Agreement.LandlordConfirmedAt);
            await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, false);
            Assert.Equal(EarlyEndOutcome.Conflict, (await service.ProposeAsync(f.Id, f.Tenant, Proposal())).Outcome);
        }
    }

    [Fact]
    public async Task EarlyEnd_pending_before_transfer_does_not_block_new_parties()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        var original = f.Contract!.Terms;
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Outcome);
        await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, true);

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        await appendices.SignAsync(f.Id, appendix.Id, f.Other);
        f.Clock.Now = new(2027, 1, 31, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.GetAsync(f.Id, f.Other, proposal.ProposalId)).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, true)).Outcome);
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Other, Proposal())).Outcome);
        Assert.Equal(original.EndDate, f.Contract.Terms.EndDate);
    }

    [Theory]
    [InlineData(15, 3)]
    [InlineData(1, 2)]
    public async Task EarlyEnd_requires_both_parties_and_reuses_the_handover_and_billing_boundary(int day, int finalMonth)
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal(day);
        var original = f.Contract!.Terms;
        var id = proposal.ProposalId;
        var created = await service.ProposeAsync(f.Id, f.Tenant, proposal);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Null(created.Agreement!.TenantConfirmedAt);
        Assert.Equal(created.Agreement, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Agreement);
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.ProposeAsync(f.Id, f.Tenant, proposal with { DepositPlan = "Changed" })).Outcome);
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.ProposeAsync(f.Id, f.Landlord, Proposal())).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.GetAsync(f.Id, f.Other, id)).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.DecideAsync(f.Id, f.Other, id, true)).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.DecideAsync(f.Id, f.Landlord, Guid.NewGuid(), true)).Outcome);

        var first = await service.DecideAsync(f.Id, f.Landlord, id, true);
        f.Clock.Now = f.Clock.Now.AddHours(1);
        Assert.Equal(first, await service.DecideAsync(f.Id, f.Landlord, id, true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        Assert.Equal(original, f.Contract.Terms);
        var agreed = await service.DecideAsync(f.Id, f.Tenant, id, true);
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        Assert.Equal(original, agreed.Agreement.OriginalTerms);
        Assert.Equal(original with { EndDate = proposal.EndDate }, f.Contract.Terms);
        Assert.Equal(agreed.Agreement, Assert.Single(f.Contract.EarlyEnds));
        Assert.False(f.Contract.HasUnstoredState);
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.DecideAsync(f.Id, f.Landlord, id, false)).Outcome);

        var facts = new HandoverFacts(f.Tenant, f.Other);
        var handover = new ContractHandoverService(f.Transactions, facts, facts, Appendices(f), f.Clock);
        var midnight = new DateTimeOffset(2027, 3, day, 0, 0, 0, TimeSpan.FromHours(7));
        f.Clock.Now = midnight.AddTicks(-1);
        Assert.Equal(RentalContractStatus.Active, (await handover.EvaluateAsync(f.Id))!.ContractStatus);
        f.Clock.Now = midnight;
        var view = (await handover.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingHandover, view.ContractStatus);
        Assert.Equal(new DateOnly(2027, finalMonth, 1), view.FinalBillingMonth);
        Assert.Equal(proposal.EndDate, Assert.Single(f.Contract.BillingTerms(view.FinalBillingMonth, original.EndDate)).EndExclusive);
        Assert.Null(view.ReturnedAt);
        Assert.Null(view.ProposalId);
        Assert.Equal(f.Input.DepositAmount, f.Contract.ExpectedHeldDepositAmount);
        Assert.Equal(agreed, await service.DecideAsync(f.Id, f.Tenant, id, true));
        Assert.NotNull(await handover.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
    }

    [Fact]
    public async Task EarlyEnd_cannot_be_backdated_or_imposed_by_one_party()
    {
        var f = new ContractFixture();
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Outcome);
        await Activate(f);
        var original = f.Contract!.Terms;
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.ProposeAsync(f.Id, f.Other, proposal)).Outcome);
        foreach (var invalid in new[] { proposal with { PaymentPlan = " " }, proposal with { DepositPlan = "" },
                     proposal with { EndDate = original.StartDate }, proposal with { EndDate = original.EndDate },
                     proposal with { ProposalId = Guid.Empty } })
            Assert.Equal(EarlyEndOutcome.Invalid, (await service.ProposeAsync(f.Id, f.Landlord, invalid)).Outcome);

        await service.ProposeAsync(f.Id, f.Landlord, proposal);
        var declined = await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, false);
        Assert.Equal(EarlyEndStatus.Declined, declined.Agreement!.Status);
        Assert.Equal(declined, await service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, false));
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, true)).Outcome);
        var next = Proposal();
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Tenant, next)).Outcome);
        await service.DecideAsync(f.Id, f.Tenant, next.ProposalId, true);
        f.Clock.Now = new(2027, 3, 14, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.DecideAsync(f.Id, f.Landlord, next.ProposalId, true)).Outcome);
        Assert.Equal(original, f.Contract.Terms);
    }
}
