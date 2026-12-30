using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private static async Task CheckOccupancyInboxAsync(ContractTest test, HttpClient client,
        Guid invitationId, string recipient, string other)
    {
        var occupant = Assert.Single(await test.RowsAsync<ContractOccupant>(), item => item.Id == invitationId);
        Assert.Equal(test.Id, occupant.RentalContractId);
        var row = await NoticeAsync();
        Assert.Equal(occupant.UserId, row.RecipientUserId);
        Assert.Equal(NotificationWorkspace.Tenant, row.Workspace);
        Assert.Equal(invitationId, row.TargetId);
        Assert.Null(row.ReadAt);

        var page = await SendAsync("/api/notifications?workspace=tenant&limit=100", recipient);
        var preview = Assert.Single(page.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == row.Id);
        Assert.Equal("occupant-changed", Text(preview, "kind"));
        Assert.Equal("tenant", Text(preview, "workspace"));
        Assert.Equal("occupancy", Text(preview, "context"));
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("readAt").ValueKind);
        Assert.False(preview.TryGetProperty("hint", out _));

        var otherPage = await SendAsync("/api/notifications?workspace=tenant&limit=100", other);
        Assert.DoesNotContain(otherPage.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == row.Id);

        var resolve = $"/api/notifications/{row.Id}/resolve";
        var confirm = $"/api/notifications/{row.Id}/confirm-opened";
        var resolved = await SendAsync(resolve, recipient);
        Assert.Equal("available", Text(resolved, "status"));
        Assert.Equal("tenant", Text(resolved, "workspace"));
        var hint = resolved.GetProperty("hint");
        Assert.Equal("occupancy", Text(hint, "type"));
        var id = hint.GetProperty("id").GetGuid();
        Assert.Equal(invitationId, id);

        await SendAsync($"{Tenants}/occupancy-invitations/{id}", recipient, error: "contract_not_found");
        var target = $"{Tenants}/occupancies/{id}";
        var detail = await SendAsync(target, recipient);
        Assert.Equal(["contractId", "createdAt", "moveInDate", "moveOutDate", "occupancyId"],
            detail.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(id, detail.GetProperty("occupancyId").GetGuid());
        Assert.Equal(occupant.RentalContractId, detail.GetProperty("contractId").GetGuid());
        Assert.Equal(occupant.MoveInDate, detail.GetProperty("moveInDate").Deserialize<DateOnly>());
        Assert.Equal(occupant.MoveOutDate, detail.GetProperty("moveOutDate").Deserialize<DateOnly?>());
        var createdAt = detail.GetProperty("createdAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, createdAt.Offset);
        Assert.Equal(occupant.CreatedAt, createdAt);

        const string unavailable = "notification_target_unavailable";
        await SendAsync(resolve, other, error: unavailable);
        await SendAsync(target, other, error: "contract_not_found");
        await SendAsync(confirm, other, new { hint }, unavailable);
        Assert.Null((await NoticeAsync()).ReadAt);

        var opened = await SendAsync(confirm, recipient, new { hint });
        var readAt = opened.GetProperty("readAt").GetDateTimeOffset();
        Assert.Equal(readAt, (await NoticeAsync()).ReadAt);
        var now = test.Clock.Now;
        try
        {
            test.Clock.Now = now.AddSeconds(1);
            var replay = await SendAsync(confirm, recipient, new { hint });
            Assert.Equal(readAt, replay.GetProperty("readAt").GetDateTimeOffset());
            Assert.Equal(readAt, (await NoticeAsync()).ReadAt);
        }
        finally
        {
            test.Clock.Now = now;
        }

        async Task<NotificationRow> NoticeAsync() =>
            Assert.Single(await test.RowsAsync<NotificationRow>(), item => item.Type == NotificationKind.OccupantChanged);

        async Task<JsonElement> SendAsync(string path, string bearer, object? body = null, string? error = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            Assert.Equal(error is null ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (error is not null)
                Assert.Equal(error, Text(json, "code"));
            return json;
        }
    }
}
