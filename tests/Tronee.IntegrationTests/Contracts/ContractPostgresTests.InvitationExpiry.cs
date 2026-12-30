using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task InvitationTargetExpiresAtLocalMidnight()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var fixture = test.Rentals;
        var owner = await fixture.LoginAtAsync(test.Landlord, test.Clock.Now);
        var recipient = await fixture.AccountAsync(verified: false);
        var other = await fixture.AccountAsync();
        using var invite = new HttpRequestMessage(HttpMethod.Post, $"{Landlords}/{test.Id}/occupancy-invitations")
        {
            Content = JsonContent.Create(new { userId = recipient.Id, moveInDate = fixture.Start })
        };
        invite.Headers.Authorization = new("Bearer", owner);
        using var response = await client.SendAsync(invite);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var notice = await NoticeAsync();
        Assert.Equal(recipient.Id, notice.RecipientUserId);
        Assert.Null(notice.ReadAt);
        var resolve = $"/api/notifications/{notice.Id}/resolve";
        var confirm = $"/api/notifications/{notice.Id}/confirm-opened";
        var end = (await test.ContractAsync())!.EndDate;
        var midnight = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var before = midnight.AddSeconds(-1);
        var outsider = await fixture.LoginAtAsync(other, before);
        var token = await fixture.LoginAtAsync(recipient, before);
        var resolved = await SendAsync(resolve, token, HttpStatusCode.OK);
        Assert.Equal("available", Text(resolved, "status"));
        var hint = resolved.GetProperty("hint");
        Assert.Equal("occupancy-invitation", Text(hint, "type"));
        var id = hint.GetProperty("id").GetGuid();
        Assert.Equal(notice.TargetId, id);
        var target = $"{Tenants}/occupancy-invitations/{id}";
        var detail = await SendAsync(target, token, HttpStatusCode.OK);
        Assert.Equal(id, detail.GetProperty("invitationId").GetGuid());
        Assert.Equal(test.Id, detail.GetProperty("contractId").GetGuid());

        test.Clock.Now = midnight;
        const string expired = "notification_target_expired";
        await SendAsync(target, token, HttpStatusCode.NotFound, "contract_not_found");
        await SendAsync(resolve, token, HttpStatusCode.Gone, expired);
        await SendAsync(confirm, token, HttpStatusCode.Gone, expired, new { hint });
        Assert.Null((await NoticeAsync()).ReadAt);

        const string unavailable = "notification_target_unavailable";
        await SendAsync(target, outsider, HttpStatusCode.NotFound, "contract_not_found");
        await SendAsync(resolve, outsider, HttpStatusCode.NotFound, unavailable);
        await SendAsync(confirm, outsider, HttpStatusCode.NotFound, unavailable, new { hint });
        Assert.Null((await NoticeAsync()).ReadAt);

        async Task<NotificationRow> NoticeAsync() =>
            Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantInvited);

        async Task<JsonElement> SendAsync(string path, string bearer, HttpStatusCode expected,
            string? error = null, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new("Bearer", bearer);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var result = await client.SendAsync(request);
            Assert.Equal(expected, result.StatusCode);
            Assert.True(result.Headers.CacheControl?.NoStore);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            if (error is not null)
                Assert.Equal(error, Text(json, "code"));
            return json;
        }
    }
}
