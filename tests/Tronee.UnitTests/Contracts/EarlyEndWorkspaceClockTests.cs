using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_tenant_decline_is_unavailable_when_workspace_check_crosses_transfer_midnight()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        var created = await service.ProposeAsync(f.Id, f.Landlord, proposal);
        var pending = Assert.IsType<EarlyEndAgreement>(created.Agreement);
        Assert.Equal(EarlyEndStatus.Pending, pending.Status);

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        await appendices.SignAsync(f.Id, appendix.Id, f.Other);
        var midnight = new DateTimeOffset(2027, 1, 31, 17, 0, 0, TimeSpan.Zero);
        f.Clock.Now = midnight.AddTicks(-1);
        var events = f.Events.ToArray();
        AssertUnchanged();
        Assert.False(f.Contract!.HasDueTransfer(f.Clock.Now));

        var checkedAccess = false;
        f.OnWorkspaceAccess = (actor, workspace) =>
        {
            Assert.Equal(f.Tenant, actor);
            Assert.Equal(RentalWorkspace.Tenant, workspace);
            checkedAccess = true;
            f.Clock.Now = midnight;
        };

        var unavailable = new EarlyEndResult(EarlyEndOutcome.Unavailable);
        Assert.Equal(unavailable, await DeclineAsync());
        Assert.True(checkedAccess);
        Assert.True(f.Contract!.HasDueTransfer(f.Clock.Now));
        AssertUnchanged();

        f.OnWorkspaceAccess = null;
        Assert.Equal(unavailable, await DeclineAsync());
        AssertUnchanged();

        ValueTask<EarlyEndResult> DeclineAsync() =>
            service.DecideAsync(f.Id, f.Tenant, proposal.ProposalId, confirm: false, side: ContractSide.Tenant);

        void AssertUnchanged()
        {
            var contract = f.Contract!;
            Assert.Equal(pending, Assert.Single(contract.EarlyEnds));
            Assert.Equal(pending.OriginalTerms, contract.Terms);
            Assert.Equal(f.Tenant, contract.PrimaryTenantUserId);
            Assert.Equal(AppendixStatus.Signed, Assert.Single(contract.Appendices).Status);
            Assert.Equal(events, f.Events);
        }
    }
}
