using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Invitation_waits_for_matching_signing_deadline_without_saving()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var day = f.Input.Terms.StartDate;
        var store = await ContractStoreFixture.FromAsync(f);
        var saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Null(await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, day));
        Assert.Empty(f.Contract!.Invitations);
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        var invite = Assert.IsType<OccupancyInvitation>(await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, day));
        Assert.Equal(invite, Assert.Single(f.Contract!.Invitations));
        Assert.Equal(saves + 1, f.Saves);
    }

    [Fact]
    public async Task Confirmation_waits_for_matching_signing_deadline_without_consuming_invitation()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var invite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate));
        var store = await ContractStoreFixture.FromAsync(f);
        var saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal(invite, Assert.Single(f.Contract!.Invitations));
        Assert.Empty(f.Contract!.Occupants);
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal(stay, Assert.Single(f.Contract!.Occupants));
        Assert.Equal(saves + 1, f.Saves);
    }

    [Fact]
    public async Task Occupancy_list_requires_matching_signing_deadline_and_never_saves()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var invite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate));
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        var store = await ContractStoreFixture.FromAsync(f);
        var saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));
        Assert.Equal(stay, Assert.Single(f.Contract!.Occupants));
        Assert.Equal(saves, f.Saves);

        store.ShiftStoredSigningDeadline = false;
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
        Assert.Equal(saves, f.Saves);
    }

    [Fact]
    public async Task Due_occupancy_reduction_waits_for_matching_signing_deadline_without_saving()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var day = f.Input.Terms.StartDate;
        var invite = Assert.IsType<OccupancyInvitation>(await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, day));
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        var appendices = Appendices(f);
        var effective = day.AddDays(2);
        var change = Assert.IsType<ContractAppendixView>(await appendices.CreateAsync(f.Id, f.Landlord, effective,
            new(OccupantCount: 1, EndOccupantIds: [stay.Id])));
        await SignAll(f, appendices, change);
        f.Clock.Now = f.Clock.Now.AddDays(2);
        var store = await ContractStoreFixture.FromAsync(f);
        var contract = f.Contract!;
        var saves = f.Saves;

        store.ShiftStoredSigningDeadline = true;
        Assert.Empty(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal(saves, f.Saves);
        Assert.Equal(AppendixStatus.Signed, Assert.Single(contract.Appendices).Status);
        Assert.Equal(2, contract.Terms.OccupantCount);
        Assert.Equal(stay, Assert.Single(contract.Occupants));
        Assert.Empty(f.Events.OfType<ContractAppendixApplied>());

        store.ShiftStoredSigningDeadline = false;
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(saves + 1, f.Saves);
        Assert.Equal(1, contract.Terms.OccupantCount);
        Assert.Equal(effective, Assert.Single(contract.Occupants).MoveOutDate);
        Assert.Single(f.Events.OfType<ContractAppendixApplied>());
    }
}
