using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Signed_transfer_allows_incoming_tenant_to_confirm_only_stays_starting_before_transfer(
        int moveInOffsetDays)
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var effective = new DateOnly(2027, 1, 4);
        var moveIn = effective.AddDays(moveInOffsetDays);
        var invite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, moveIn));

        var transfer = new TenantTransfer(f.Other, effective, new(0, 2_000_000m, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await appendices.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await appendices.SignAsync(f.Id, appendix.Id, f.Other))!.Status);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);

        var stay = await occupancy.ConfirmAsync(f.Id, invite.Id, f.Other);
        if (moveIn >= effective)
        {
            Assert.Null(stay);
            Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));
        }
        else
        {
            Assert.NotNull(stay);
            Assert.Equal(f.Other, stay.UserId);
            Assert.Equal(moveIn, stay.MoveInDate);
            Assert.Null(stay.MoveOutDate);
        }

        f.Clock.Now = f.Clock.Now.AddDays(1);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        var occupants = await occupancy.ListAsync(f.Id, f.Landlord);
        if (stay is null)
            Assert.Empty(occupants);
        else
            Assert.Equal(stay with { MoveOutDate = effective }, Assert.Single(occupants));
    }
}
