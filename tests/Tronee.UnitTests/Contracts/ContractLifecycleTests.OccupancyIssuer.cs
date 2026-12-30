using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Due_transfer_blocks_new_stays_and_invites_then_only_landlord_invitation_remains_valid(
        bool invitedByLandlord)
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var effective = new DateOnly(2027, 1, 4);
        var invitee = Guid.NewGuid();
        var issuer = invitedByLandlord ? f.Landlord : f.Tenant;
        var invite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, issuer, invitee, effective));
        Assert.Equal(issuer, invite.IssuerId);

        var transfer = new TenantTransfer(f.Other, effective, new(0, 2_000_000m, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await appendices.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await appendices.SignAsync(f.Id, appendix.Id, f.Other))!.Status);

        f.Clock.Now = new DateTimeOffset(effective.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invite.Id, invitee));
        Assert.Null(await occupancy.InviteAsync(f.Id, issuer, Guid.NewGuid(), effective));
        Assert.Equal(invite, Assert.Single(f.Contract!.Invitations));
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));

        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        var stay = await occupancy.ConfirmAsync(f.Id, invite.Id, invitee);
        var occupants = await occupancy.ListAsync(f.Id, f.Landlord);
        if (invitedByLandlord)
        {
            Assert.NotNull(stay);
            Assert.Equal(invite.Id, stay.Id);
            Assert.Equal(invitee, stay.UserId);
            Assert.Equal(effective, stay.MoveInDate);
            Assert.Null(stay.MoveOutDate);
            Assert.Equal(stay, Assert.Single(occupants));
        }
        else
        {
            Assert.Null(stay);
            Assert.Empty(occupants);
        }
    }

    [Fact]
    public async Task Returning_primary_tenant_cannot_replay_or_revive_an_invitation_from_before_both_transfers()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var moveIn = new DateOnly(2027, 1, 6);
        var tenantInvite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, Guid.NewGuid(), moveIn));
        var landlordInvite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Landlord, Guid.NewGuid(), moveIn));

        var deposit = new TenantTransferDeposit(0, f.Input.DepositAmount, 0);
        await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, new(2027, 1, 4), deposit);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        await ApplyDepositTransfer(f, appendices, f.Other, f.Tenant, new(2027, 1, 5), deposit);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);

        Assert.Null(await occupancy.InviteAsync(f.Id, f.Tenant, tenantInvite.UserId, moveIn));
        Assert.Null(await occupancy.ConfirmAsync(f.Id, tenantInvite.Id, tenantInvite.UserId));
        Assert.Equal(tenantInvite, f.Contract!.FindInvitation(tenantInvite.Id));
        Assert.Empty(await occupancy.ListAsync(f.Id, f.Landlord));

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var newInvite = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, Guid.NewGuid(), moveIn));
        Assert.Equal(f.Tenant, newInvite.IssuerId);
        Assert.Equal(newInvite, await occupancy.InviteAsync(f.Id, f.Tenant, newInvite.UserId, moveIn));

        var stay = Assert.IsType<ContractOccupant>(
            await occupancy.ConfirmAsync(f.Id, landlordInvite.Id, landlordInvite.UserId));
        Assert.Equal(landlordInvite.Id, stay.Id);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
    }

    [Fact]
    public async Task Due_transfer_waiting_for_its_document_cannot_leave_a_live_invitation_after_a_round_trip()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var policy = new AppendixPolicy();
        var documents = new DelayedAppendixDocument(policy);
        var appendices = new ContractAppendixService(f.Transactions, policy, documents, f.Clock);
        var effective = new DateOnly(2027, 1, 4);
        var moveIn = effective.AddDays(2);
        var deposit = new TenantTransferDeposit(0, f.Input.DepositAmount, 0);
        var transfer = Assert.IsType<ContractAppendixView>(await appendices.CreateAsync(f.Id, f.Landlord, effective,
            new(Transfer: new(f.Other, effective, deposit, []))));
        await appendices.SignAsync(f.Id, transfer.Id, f.Landlord);
        await appendices.SignAsync(f.Id, transfer.Id, f.Tenant);
        var waiting = (await appendices.SignAsync(f.Id, transfer.Id, f.Other))!;
        Assert.Equal(AppendixStatus.AwaitingDocument, waiting.Status);
        Assert.Equal(3, waiting.Signatures.Count);
        Assert.Null(waiting.FinalDocument);

        var midnight = new DateTimeOffset(effective.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        f.Clock.Now = midnight.AddTicks(-TimeSpan.TicksPerMicrosecond);
        var earlier = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, Guid.NewGuid(), moveIn));
        f.Clock.Now = midnight;
        Assert.Null(await occupancy.ConfirmAsync(f.Id, earlier.Id, earlier.UserId));
        f.Clock.Now = midnight.AddHours(9);
        var newcomer = Guid.NewGuid();
        Assert.Null(await occupancy.InviteAsync(f.Id, f.Tenant, newcomer, moveIn));
        Assert.Equal(earlier, Assert.Single(f.Contract!.Invitations));
        Assert.Empty(f.Contract!.Occupants);

        documents.Ready = true;
        Assert.Equal(AppendixStatus.Signed, (await appendices.RetryDocumentAsync(f.Id, transfer.Id))!.Status);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        await ApplyDepositTransfer(f, appendices, f.Other, f.Tenant, effective.AddDays(1), deposit);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
        Assert.Null(await occupancy.ConfirmAsync(f.Id, earlier.Id, earlier.UserId));
        Assert.Equal(earlier, Assert.Single(f.Contract!.Invitations));
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var fresh = Assert.IsType<OccupancyInvitation>(
            await occupancy.InviteAsync(f.Id, f.Tenant, newcomer, moveIn));
        Assert.Equal(f.Clock.Now, fresh.CreatedAt);
        Assert.Equal(fresh.Id, (await occupancy.ConfirmAsync(f.Id, fresh.Id, newcomer))!.Id);
    }
}
