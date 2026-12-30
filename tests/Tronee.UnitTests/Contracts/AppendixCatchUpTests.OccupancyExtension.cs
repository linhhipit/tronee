using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class AppendixCatchUpTests
{
    [Fact]
    public async Task Appx03_valid_extension_still_guards_capacity_after_an_expired_change()
    {
        var service = await Activate();
        var end = new DateOnly(2027, 5, 1);
        var extended = end.AddMonths(1);
        Assert.Equal((end, 2), (f.Input.Terms.EndDate, f.Input.Terms.OccupantCount));

        var staleExtension = await Sign(service, Late, new(MonthlyRent: 5_000_000m, EndDate: extended));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var increase = await Sign(service, end, new(OccupantCount: 3));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var rent = await Sign(service, Early, new(MonthlyRent: 4_000_000m));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var extension = await Sign(service, end, new(EndDate: extended, OccupantCount: 1));
        Assert.Equal(2, extension.Previous.OccupantCount);

        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, Early.AddDays(-1)))!;
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));

        AtMidnight(end);
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((rent.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((staleExtension.Id, AppendixStatus.Conflict), (second.Id, second.Status)),
            third => Assert.Equal((increase.Id, AppendixStatus.Conflict), (third.Id, third.Status)),
            fourth => Assert.Equal((extension.Id, AppendixStatus.Applied), (fourth.Id, fourth.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal((extended, 1), (current.Terms.EndDate, current.Terms.OccupantCount));
    }
}
