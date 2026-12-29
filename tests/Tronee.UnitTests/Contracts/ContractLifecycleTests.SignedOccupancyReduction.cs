using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Signed_reduction_blocks_confirmation_of_an_overlapping_stay_before_it_takes_effect(int moveInOffset)
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var effective = new DateOnly(2027, 1, 5);
        var invitation = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, effective.AddDays(moveInOffset)))!;
        var reduction = (await appendices.CreateAsync(f.Id, f.Landlord, effective, new(OccupantCount: 1)))!;
        await SignAll(f, appendices, reduction);

        Assert.Equal(2, f.Contract!.Terms.OccupantCount);
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invitation.Id, f.Other));
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));

        f.Clock.Now = new(2027, 1, 5, 5, 0, 0, TimeSpan.Zero);
        var applied = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal(reduction.Id, applied.Id);
        Assert.Equal(AppendixStatus.Applied, applied.Status);
        Assert.Equal(1, f.Contract!.Terms.OccupantCount);
    }
}
