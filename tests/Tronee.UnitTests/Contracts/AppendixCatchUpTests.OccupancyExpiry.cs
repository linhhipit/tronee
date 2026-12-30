using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class AppendixCatchUpTests
{
    [Fact]
    public async Task Appx03_conflicting_extension_does_not_reduce_capacity_at_expiry()
    {
        var expiry = new DateOnly(2027, 5, 1);
        Assert.Equal((expiry, 2), (f.Input.Terms.EndDate, f.Input.Terms.OccupantCount));
        var service = await Activate();
        var extension = await Sign(service, Late, new(MonthlyRent: 5_000_000m, EndDate: expiry.AddMonths(1)));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var reduction = await Sign(service, expiry, new(OccupantCount: 1));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var rent = await Sign(service, Early, new(MonthlyRent: 4_000_000m));

        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var moveIn = Early.AddDays(-1);
        var invite = Assert.IsType<OccupancyInvitation>(await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, moveIn));
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal((f.Other, moveIn), (stay.UserId, stay.MoveInDate));
        Assert.Null(stay.MoveOutDate);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));

        AtMidnight(expiry);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((rent.Id, Early, AppendixStatus.Applied),
                (first.Id, first.EffectiveDate, first.Status)),
            second => Assert.Equal((extension.Id, Late, AppendixStatus.Conflict),
                (second.Id, second.EffectiveDate, second.Status)),
            third => Assert.Equal((reduction.Id, expiry, AppendixStatus.Conflict),
                (third.Id, third.EffectiveDate, third.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal(RentalContractStatus.AwaitingHandover, current.Status);
        Assert.Equal((expiry, 2, 4_000_000m),
            (current.Terms.EndDate, current.Terms.OccupantCount, current.Terms.MonthlyRent));
        Assert.Equal(stay with { MoveOutDate = expiry }, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
    }
}
