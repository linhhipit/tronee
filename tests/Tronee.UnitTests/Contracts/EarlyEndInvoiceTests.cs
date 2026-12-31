using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_rechecks_issued_periods_on_creation_and_each_new_confirmation()
    {
        var f = new ContractFixture();
        await Activate(f);
        var store = await ContractStoreFixture.FromAsync(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var original = f.Contract!.Terms;
        var proposal = Proposal();
        var id = proposal.ProposalId;

        void AssertCheckedOnce(DateOnly end)
        {
            Assert.Equal(end, Assert.Single(store.IssuedPeriodChecks));
            store.IssuedPeriodChecks.Clear();
        }

        store.CutsIssuedPeriod = true;
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.ProposeAsync(f.Id, f.Other, proposal)).Outcome);
        var saves = store.Saves;
        store.ShiftStoredSigningDeadline = true;
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Outcome);
        store.ShiftStoredSigningDeadline = false;
        Assert.Equal(saves, store.Saves);
        Assert.Empty(store.IssuedPeriodChecks);
        Assert.Empty(f.Contract.EarlyEnds);
        Assert.Equal(original, f.Contract.Terms);

        Assert.Equal(EarlyEndOutcome.Conflict, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Outcome);
        AssertCheckedOnce(proposal.EndDate);
        Assert.Empty(f.Contract.EarlyEnds);
        Assert.Equal(original, f.Contract.Terms);

        store.CutsIssuedPeriod = false;
        var other = Proposal(16);
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Tenant, other)).Outcome);
        AssertCheckedOnce(other.EndDate);
        store.CutsIssuedPeriod = true;
        var declined = await service.DecideAsync(f.Id, f.Tenant, other.ProposalId, false);
        Assert.Equal(EarlyEndStatus.Declined, declined.Agreement!.Status);
        Assert.Equal(declined, await service.DecideAsync(f.Id, f.Tenant, other.ProposalId, false));
        Assert.Empty(store.IssuedPeriodChecks);
        Assert.Equal(declined.Agreement, Assert.Single(f.Contract.EarlyEnds));
        Assert.Equal(original, f.Contract.Terms);

        store.CutsIssuedPeriod = false;
        var created = await service.ProposeAsync(f.Id, f.Tenant, proposal);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        AssertCheckedOnce(proposal.EndDate);
        store.CutsIssuedPeriod = true;
        var pending = new EarlyEndResult(EarlyEndOutcome.Found, created.Agreement);
        Assert.Equal(pending, await service.ProposeAsync(f.Id, f.Tenant, proposal));
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.GetAsync(f.Id, f.Other, id)).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.DecideAsync(f.Id, f.Other, id, true)).Outcome);
        saves = store.Saves;
        store.ShiftStoredSigningDeadline = true;
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.GetAsync(f.Id, f.Tenant, id)).Outcome);
        Assert.Equal(EarlyEndOutcome.Unavailable, (await service.DecideAsync(f.Id, f.Landlord, id, true)).Outcome);
        store.ShiftStoredSigningDeadline = false;
        Assert.Equal(saves, store.Saves);
        Assert.Equal(pending, await service.GetAsync(f.Id, f.Tenant, id));
        Assert.Empty(store.IssuedPeriodChecks);
        Assert.Equal(original, f.Contract.Terms);

        Assert.Equal(EarlyEndOutcome.Conflict, (await service.DecideAsync(f.Id, f.Landlord, id, true)).Outcome);
        AssertCheckedOnce(proposal.EndDate);
        Assert.Equal(created.Agreement, Assert.Single(f.Contract.EarlyEnds, x => x.Proposal.ProposalId == id));
        Assert.Equal(original, f.Contract.Terms);

        store.CutsIssuedPeriod = false;
        var first = await service.DecideAsync(f.Id, f.Landlord, id, true);
        AssertCheckedOnce(proposal.EndDate);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        Assert.Equal(f.Clock.Now, first.Agreement.LandlordConfirmedAt);
        Assert.Null(first.Agreement.TenantConfirmedAt);
        Assert.Equal(original, f.Contract.Terms);
        f.Clock.Now = f.Clock.Now.AddHours(1);
        store.CutsIssuedPeriod = true;
        Assert.Equal(EarlyEndOutcome.Conflict, (await service.DecideAsync(f.Id, f.Tenant, id, true)).Outcome);
        AssertCheckedOnce(proposal.EndDate);
        Assert.Equal(first.Agreement, Assert.Single(f.Contract.EarlyEnds, x => x.Proposal.ProposalId == id));
        Assert.Equal(original, f.Contract.Terms);
        Assert.Equal(first, await service.GetAsync(f.Id, f.Tenant, id));
        Assert.Equal(first, await service.DecideAsync(f.Id, f.Landlord, id, true));
        Assert.Empty(store.IssuedPeriodChecks);
        Assert.Equal(first.Agreement, Assert.Single(f.Contract.EarlyEnds, x => x.Proposal.ProposalId == id));
        Assert.Equal(original, f.Contract.Terms);

        store.CutsIssuedPeriod = false;
        var agreed = await service.DecideAsync(f.Id, f.Tenant, id, true);
        AssertCheckedOnce(proposal.EndDate);
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        Assert.Equal(first.Agreement.LandlordConfirmedAt, agreed.Agreement.LandlordConfirmedAt);
        Assert.Equal(f.Clock.Now, agreed.Agreement.TenantConfirmedAt);
        store.CutsIssuedPeriod = true;
        Assert.Equal(agreed, await service.DecideAsync(f.Id, f.Tenant, id, true));
        Assert.Empty(store.IssuedPeriodChecks);
        Assert.Equal(agreed.Agreement, Assert.Single(f.Contract.EarlyEnds, x => x.Proposal.ProposalId == id));
        Assert.Equal(declined.Agreement, Assert.Single(f.Contract.EarlyEnds, x => x.Proposal.ProposalId == other.ProposalId));
        Assert.Equal(original with { EndDate = proposal.EndDate }, f.Contract.Terms);
    }
}
