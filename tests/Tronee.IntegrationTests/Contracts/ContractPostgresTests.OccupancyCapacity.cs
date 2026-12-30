using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyConfirmationProtectsLastPlace()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var contract = await test.ContractAsync();
        Assert.NotNull(contract);
        Assert.Equal(2, contract.OccupantCount);
        Assert.Empty(await test.RowsAsync<ContractOccupant>());

        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var first = await test.Rentals.AccountAsync(displayName: "Guest Alpha");
        var second = await test.Rentals.AccountAsync(displayName: "Guest Beta");
        var moveIn = test.Rentals.Start;
        foreach (var account in new[] { first, second })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/{test.Id}/occupancy-invitations")
            {
                Content = JsonContent.Create(new { userId = account.Id, moveInDate = moveIn })
            };
            request.Headers.Authorization = new("Bearer", tenant);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        var invitations = await test.RowsAsync<OccupancyInvitationRow>();
        Assert.Equal(2, invitations.Count);
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var (winner, loser) = await test.Rentals.RaceAsync("INSERT INTO \"ContractOccupants\"",
            () => ConfirmAsync(first), () => ConfirmAsync(second));
        Assert.Equal(HttpStatusCode.OK, winner.Status);
        Assert.Equal(HttpStatusCode.Conflict, loser.Status);
        Assert.Equal("contract_occupancy_unavailable", Text(loser.Body, "code"));
        var problem = loser.Body.GetRawText().Replace("-", string.Empty, StringComparison.Ordinal);
        foreach (var value in new[] { winner.Account.Id.ToString("N"), winner.Id.ToString("N"), winner.Account.Email,
            winner.Account == first ? "Guest Alpha" : "Guest Beta" })
            Assert.DoesNotContain(value, problem, StringComparison.OrdinalIgnoreCase);

        var body = winner.Body;
        Assert.Equal(["contractId", "createdAt", "moveInDate", "moveOutDate", "occupancyId"],
            body.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(winner.Id, body.GetProperty("occupancyId").GetGuid());
        Assert.Equal(test.Id, body.GetProperty("contractId").GetGuid());
        Assert.Equal(moveIn, body.GetProperty("moveInDate").Deserialize<DateOnly>());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("moveOutDate").ValueKind);
        var createdAt = body.GetProperty("createdAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, createdAt.Offset);
        Assert.Equal(test.Clock.Now, createdAt);

        using var read = new HttpRequestMessage(HttpMethod.Get, $"{Tenants}/occupancies/{winner.Id}");
        read.Headers.Authorization = new("Bearer", loser.Account.Token);
        using var denied = await client.SendAsync(read);
        Assert.True(denied.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal("contract_not_found", Text(await denied.Content.ReadFromJsonAsync<JsonElement>(), "code"));

        var expected = new ContractOccupant(winner.Id, test.Id, winner.Account.Id, moveIn, null, test.Clock.Now);
        Assert.Equal(expected, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        Assert.Equivalent(invitations, await test.RowsAsync<OccupancyInvitationRow>(), strict: true);
        var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantChanged);
        Assert.Equal(winner.Account.Id, notice.RecipientUserId);
        Assert.Equal(NotificationWorkspace.Tenant, notice.Workspace);
        Assert.Equal(winner.Id, notice.TargetId);

        async Task<(RentalPostgresFixture.Account Account, Guid Id, HttpStatusCode Status, JsonElement Body)>
            ConfirmAsync(RentalPostgresFixture.Account account)
        {
            var id = Assert.Single(invitations, row => row.UserId == account.Id).Id;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/occupancy-invitations/{id}/confirm");
            request.Headers.Authorization = new("Bearer", account.Token);
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (account, id, response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }
    }
}
