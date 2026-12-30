using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class AppendixCatchUpTests
{
    [Fact]
    public async Task Appx03_stale_rent_does_not_block_confirmation_or_close_the_stay()
    {
        var service = await Activate();
        var (earlier, later) = await SignConflictingRents(service);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var moveIn = Early.AddDays(-1);
        var invite = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, moveIn))!;
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal((f.Other, moveIn), (stay.UserId, stay.MoveInDate));
        Assert.Null(stay.MoveOutDate);

        AtMidnight(Late);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((earlier.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((later.Id, AppendixStatus.Conflict), (second.Id, second.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal((4_000_000m, 2), (current.Terms.MonthlyRent, current.Terms.OccupantCount));
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
    }

    [Fact]
    public async Task Appx03_signed_reduction_after_stale_rent_still_blocks_confirmation()
    {
        var service = await Activate();
        var (earlier, later) = await SignConflictingRents(service);
        var effective = Late.AddDays(1);
        var reduction = await Sign(service, effective, new(OccupantCount: 1));
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, Early.AddDays(-1)))!;
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));

        AtMidnight(effective);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((earlier.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((later.Id, AppendixStatus.Conflict), (second.Id, second.Status)),
            third => Assert.Equal((reduction.Id, AppendixStatus.Applied), (third.Id, third.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal((4_000_000m, 1), (current.Terms.MonthlyRent, current.Terms.OccupantCount));
    }

    private async Task<(ContractAppendixView Earlier, ContractAppendixView Later)> SignConflictingRents(
        ContractAppendixService service)
    {
        Assert.Equal((3_000_000m, 2), (f.Input.Terms.MonthlyRent, f.Input.Terms.OccupantCount));
        var later = await Sign(service, Late, new(MonthlyRent: 5_000_000m));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var earlier = await Sign(service, Early, new(MonthlyRent: 4_000_000m));
        return (earlier, later);
    }
}
