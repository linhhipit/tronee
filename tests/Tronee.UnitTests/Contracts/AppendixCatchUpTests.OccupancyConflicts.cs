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

    [Fact]
    public async Task Appx03_duplicate_move_out_allows_confirmation_and_keeps_the_first_move_out_date()
    {
        f.Input = f.Input with { Terms = f.Input.Terms with { OccupantCount = 4 } };
        var service = await Activate();
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var inviteC = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, Early.AddDays(-2)))!;
        var stayC = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, inviteC.Id, f.Other));
        Assert.Null(stayC.MoveOutDate);

        var earlier = await Sign(service, Early, new(OccupantCount: 3, EndOccupantIds: [stayC.Id]));
        Assert.Equal(4, earlier.Previous.OccupantCount);
        var duplicate = await Sign(service, Late, new(OccupantCount: 2, EndOccupantIds: [stayC.Id]));
        Assert.Equal(3, duplicate.Previous.OccupantCount);

        var userD = Guid.NewGuid();
        var moveIn = Early.AddDays(-1);
        var inviteD = (await occupancy.InviteAsync(f.Id, f.Tenant, userD, moveIn))!;
        var stayD = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, inviteD.Id, userD));
        Assert.Equal((userD, moveIn), (stayD.UserId, stayD.MoveInDate));
        Assert.Null(stayD.MoveOutDate);
        Assert.Equal(stayC, Assert.Single(await occupancy.ListAsync(f.Id, f.Other)));

        AtMidnight(Late);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((earlier.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((duplicate.Id, AppendixStatus.Conflict), (second.Id, second.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal(3, current.Terms.OccupantCount);
        Assert.Equal(stayC with { MoveOutDate = Early }, Assert.Single(await occupancy.ListAsync(f.Id, f.Other)));
        Assert.Equal(stayD, Assert.Single(await occupancy.ListAsync(f.Id, userD)));
    }

    [Fact]
    public async Task Appx03_signed_reduction_after_duplicate_move_out_still_blocks_confirmation()
    {
        f.Input = f.Input with { Terms = f.Input.Terms with { OccupantCount = 4 } };
        var service = await Activate();
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var inviteC = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, Early.AddDays(-2)))!;
        var stayC = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, inviteC.Id, f.Other));
        Assert.Null(stayC.MoveOutDate);

        var earlier = await Sign(service, Early, new(OccupantCount: 3, EndOccupantIds: [stayC.Id]));
        Assert.Equal(4, earlier.Previous.OccupantCount);
        var duplicate = await Sign(service, Late, new(Rules: "Updated rules", EndOccupantIds: [stayC.Id]));
        var effective = Late.AddDays(1);
        var reduction = await Sign(service, effective, new(OccupantCount: 1));
        Assert.Equal(3, reduction.Previous.OccupantCount);

        var userD = Guid.NewGuid();
        var inviteD = (await occupancy.InviteAsync(f.Id, f.Tenant, userD, Early.AddDays(-1)))!;
        Assert.Null(await occupancy.ConfirmAsync(f.Id, inviteD.Id, userD));
        Assert.Equal(stayC, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));

        AtMidnight(effective);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((earlier.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((duplicate.Id, AppendixStatus.Conflict), (second.Id, second.Status)),
            third => Assert.Equal((reduction.Id, AppendixStatus.Applied), (third.Id, third.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal((1, f.Input.Terms.Rules), (current.Terms.OccupantCount, current.Terms.Rules));
        Assert.Equal(stayC with { MoveOutDate = Early }, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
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
