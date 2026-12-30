using System.Net;
using System.Net.Http.Json;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OnlyInvitedAccountCanOpenAnOccupancyInvitation()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var fixture = test.Rentals;
        var moveIn = fixture.Start;
        var now = test.Clock.Now;
        var owner = await fixture.LoginAtAsync(test.Landlord, now);
        var tenant = await fixture.LoginAtAsync(test.Tenant, now);
        var recipient = await fixture.AccountAsync(verified: false);
        var other = await fixture.AccountAsync();
        await CheckInvitationInputsAsync(client, test.Id, owner, recipient.Id, moveIn);
        await CheckInvitationDeniedAsync(test, client, recipient.Id, owner, tenant, other.Token);
        Assert.Empty(await test.RowsAsync<OccupancyInvitationRow>());
        Assert.DoesNotContain(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantInvited);

        await InviteAsync(Landlords, owner);
        var row = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>());
        var invitation = new OccupancyInvitation(row.Id, recipient.Id, moveIn, test.Id, test.Landlord.Id, now);
        Assert.Equal(new OccupancyInvitationRow(invitation.Id, test.Id, test.Landlord.Id, recipient.Id, moveIn, now), row);
        test.Clock.Now = now.AddMinutes(1);
        await InviteAsync(Tenants, tenant);
        Assert.Equal(row, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Empty(await test.RowsAsync<ContractOccupant>());
        await CheckInvitationReadsAsync(client, invitation, recipient.Token, owner, other.Token);
        await CheckInvitationInboxAsync(test, client, invitation, recipient.Token, other.Token);
        await CheckInvitationVerifiedAsync(test, client, tenant);

        async Task InviteAsync(string path, string bearer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/{test.Id}/occupancy-invitations")
            {
                Content = JsonContent.Create(new { userId = recipient.Id, moveInDate = moveIn })
            };
            request.Headers.Authorization = new("Bearer", bearer);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
    }
}
