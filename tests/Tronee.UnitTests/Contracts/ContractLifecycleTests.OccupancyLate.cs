using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Late_transfer_revokes_outgoing_tenant_visibility_at_midnight_and_prevents_reusing_their_pending_invite()
    {
        var f = new ContractFixture();
        f.Input = f.Input with { Terms = f.Input.Terms with { OccupantCount = 3 } };
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var effective = new DateOnly(2027, 1, 4);
        var resident = Guid.NewGuid();
        var invitee = Guid.NewGuid();
        var accepted = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, resident, effective.AddDays(-1)));
        var stay = Assert.IsType<ContractOccupant>(
            await occupancy.ConfirmAsync(f.Id, accepted.Id, resident));
        var pending = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, invitee, effective));

        var transfer = new TenantTransfer(f.Other, effective, new(0, 2_000_000m, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await appendices.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await appendices.SignAsync(f.Id, appendix.Id, f.Other))!.Status);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Tenant)));
        Assert.Equal(pending, await occupancy.InviteAsync(f.Id, f.Tenant, invitee, effective));

        f.Clock.Now = new DateTimeOffset(effective.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Tenant));
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, resident)));
        Assert.Null(await occupancy.InviteAsync(f.Id, f.Tenant, invitee, effective));

        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Other)));
        Assert.Null(await occupancy.InviteAsync(f.Id, f.Other, invitee, effective));
        Assert.Equal(stay, Assert.Single(f.Contract!.Occupants));
        Assert.Equal(new[] { accepted, pending }, f.Contract!.Invitations.OrderBy(x => x.MoveInDate));
    }
}
