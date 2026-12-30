using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyConfirmationIsPrivateAndIdempotent()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var fixture = test.Rentals;
        var moveIn = fixture.Start;
        var tenant = await fixture.LoginAtAsync(test.Tenant, test.Clock.Now);
        var recipient = await fixture.AccountAsync(verified: false);
        var other = await fixture.AccountAsync();
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var invitationId = await InviteAsync(recipient.Id);
        var otherId = await InviteAsync(other.Id);
        var invitation = $"{Tenants}/occupancy-invitations/{invitationId}";
        var confirm = $"{invitation}/confirm";
        var stay = $"{Tenants}/occupancies/{invitationId}";
        const string missing = "contract_not_found";
        const string invalid = "contract_invalid_occupancy_confirmation";

        foreach (var (method, path) in new[] { (HttpMethod.Post, confirm), (HttpMethod.Get, stay) })
        {
            await SendAsync(method, path, null, HttpStatusCode.Unauthorized, "contract_sign_in_required");
            await SendAsync(method, path, admin.Token, HttpStatusCode.Forbidden, "contract_action_forbidden");
        }

        await SendAsync(HttpMethod.Post, confirm, other.Token, HttpStatusCode.NotFound, missing);
        await SendAsync(HttpMethod.Post, $"{Tenants}/occupancy-invitations/{Guid.NewGuid()}/confirm",
            recipient.Token, HttpStatusCode.NotFound, missing);
        await SendAsync(HttpMethod.Post, confirm + "?extra=1", recipient.Token, HttpStatusCode.BadRequest, invalid);
        await SendAsync(HttpMethod.Post, confirm, recipient.Token, HttpStatusCode.BadRequest, invalid, new { });
        await ChunkedAsync([0x20], HttpStatusCode.BadRequest);
        await SendAsync(HttpMethod.Get, stay, recipient.Token, HttpStatusCode.NotFound, missing);
        Assert.Empty(await test.RowsAsync<ContractOccupant>());
        Assert.DoesNotContain(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantChanged);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var expected = new ContractOccupant(invitationId, test.Id, recipient.Id, moveIn, null, test.Clock.Now);
        Task<JsonElement> ConfirmAsync() => SendAsync(HttpMethod.Post, confirm, recipient.Token);
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"ContractOccupants\"", ConfirmAsync, ConfirmAsync);
        CheckStay(first, expected);
        CheckStay(second, expected);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        CheckStay(await ConfirmAsync(), expected);
        CheckStay(await ChunkedAsync([], HttpStatusCode.OK), expected);
        CheckStay(await SendAsync(HttpMethod.Get, stay, recipient.Token), expected);
        await SendAsync(HttpMethod.Get, invitation, recipient.Token, HttpStatusCode.NotFound, missing);
        await SendAsync(HttpMethod.Get, $"{Tenants}/occupancies/{Guid.NewGuid()}", recipient.Token, HttpStatusCode.NotFound, missing);
        foreach (var token in new[] { other.Token, tenant })
        {
            await SendAsync(HttpMethod.Get, stay, token, HttpStatusCode.NotFound, missing);
            await SendAsync(HttpMethod.Post, confirm, token, HttpStatusCode.NotFound, missing);
        }
        await SendAsync(HttpMethod.Post, $"{Tenants}/occupancy-invitations/{otherId}/confirm",
            other.Token, HttpStatusCode.Conflict, "contract_occupancy_unavailable");
        var stored = Assert.Single(await test.RowsAsync<ContractOccupant>());
        Assert.Equal(expected, stored);
        Assert.Equal(test.Tenant.Id, (await test.ContractAsync())!.PrimaryTenantUserId);
        Assert.False(InvoiceAccess.CanRead(stored.UserId, test.Tenant.Id, []));
        Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
        await SendAsync(HttpMethod.Get, $"{Tenants}/{test.Id}", recipient.Token, HttpStatusCode.NotFound, missing);
        await CheckOccupancyInboxAsync(test, client, invitationId, recipient.Token, other.Token);

        var moveOut = moveIn.AddDays(1);
        await test.ReadAsync(contract =>
        {
            contract.CloseOccupancy(moveOut, row => row.Id == invitationId);
            return contract.FindOccupant(invitationId);
        });
        var closed = expected with { MoveOutDate = moveOut };
        Assert.Equal(closed, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        CheckStay(await SendAsync(HttpMethod.Get, stay, recipient.Token), closed);
        CheckStay(await ConfirmAsync(), closed);
        await SendAsync(HttpMethod.Get, stay, other.Token, HttpStatusCode.NotFound, missing);
        var changes = (await test.RowsAsync<NotificationRow>()).Where(row => row.Type == NotificationKind.OccupantChanged);
        Assert.Collection(changes, row => Assert.Equal(invitationId, row.TargetId), row => Assert.Equal(invitationId, row.TargetId));

        async Task<JsonElement> ChunkedAsync(byte[] bytes, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, confirm) { Content = new ByteArrayContent(bytes) };
            request.Headers.TransferEncodingChunked = true;
            request.Headers.Authorization = new("Bearer", recipient.Token);
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(status, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (status == HttpStatusCode.BadRequest)
                Assert.Equal(invalid, Text(result, "code"));
            return result;
        }

        async Task<Guid> InviteAsync(Guid userId)
        {
            await SendAsync(HttpMethod.Post, $"{Tenants}/{test.Id}/occupancy-invitations", tenant,
                HttpStatusCode.Accepted, body: new { userId, moveInDate = moveIn });
            return Assert.Single(await test.RowsAsync<OccupancyInvitationRow>(), row => row.UserId == userId).Id;
        }

        async Task<JsonElement> SendAsync(HttpMethod method, string path, string? token,
            HttpStatusCode status = HttpStatusCode.OK, string? error = null, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token is not null)
                request.Headers.Authorization = new("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(status, response.StatusCode);
            if (status == HttpStatusCode.Accepted)
            {
                Assert.Empty(await response.Content.ReadAsByteArrayAsync());
                return default;
            }
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (error is not null)
                Assert.Equal(error, Text(json, "code"));
            return json;
        }

        static void CheckStay(JsonElement json, ContractOccupant occupant)
        {
            Assert.Equal(["contractId", "createdAt", "moveInDate", "moveOutDate", "occupancyId"],
                json.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(occupant.Id, json.GetProperty("occupancyId").GetGuid());
            Assert.Equal(occupant.RentalContractId, json.GetProperty("contractId").GetGuid());
            Assert.Equal(occupant.MoveInDate, json.GetProperty("moveInDate").Deserialize<DateOnly>());
            Assert.Equal(occupant.MoveOutDate, json.GetProperty("moveOutDate").Deserialize<DateOnly?>());
            var created = json.GetProperty("createdAt").GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, created.Offset);
            Assert.Equal(occupant.CreatedAt, created);
        }
    }
}
