using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task InvitationTargetExpiresAtLocalMidnight()
    {
        await CheckReturningTenantInvitationAsync();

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
        var resolved = await SendInvitationRequestAsync(client, resolve, token, HttpStatusCode.OK);
        Assert.Equal("available", Text(resolved, "status"));
        var hint = resolved.GetProperty("hint");
        Assert.Equal("occupancy-invitation", Text(hint, "type"));
        var id = hint.GetProperty("id").GetGuid();
        Assert.Equal(notice.TargetId, id);
        var target = $"{Tenants}/occupancy-invitations/{id}";
        var detail = await SendInvitationRequestAsync(client, target, token, HttpStatusCode.OK);
        Assert.Equal(id, detail.GetProperty("invitationId").GetGuid());
        Assert.Equal(test.Id, detail.GetProperty("contractId").GetGuid());

        test.Clock.Now = midnight;
        const string expired = "notification_target_expired";
        await SendInvitationRequestAsync(client, target, token, HttpStatusCode.NotFound, "contract_not_found");
        await SendInvitationRequestAsync(client, resolve, token, HttpStatusCode.Gone, expired);
        await SendInvitationRequestAsync(client, confirm, token, HttpStatusCode.Gone, expired, new { hint });
        Assert.Null((await NoticeAsync()).ReadAt);

        const string unavailable = "notification_target_unavailable";
        await SendInvitationRequestAsync(client, target, outsider, HttpStatusCode.NotFound, "contract_not_found");
        await SendInvitationRequestAsync(client, resolve, outsider, HttpStatusCode.NotFound, unavailable);
        await SendInvitationRequestAsync(client, confirm, outsider, HttpStatusCode.NotFound, unavailable, new { hint });
        Assert.Null((await NoticeAsync()).ReadAt);

        async Task<NotificationRow> NoticeAsync() =>
            Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantInvited);
    }

    private static async Task CheckReturningTenantInvitationAsync()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        using var client = test.Rentals.NewTestClient();
        var fixture = test.Rentals;
        var start = fixture.Start;
        var incoming = await fixture.AccountAsync();
        var recipient = await fixture.AccountAsync();
        var tenant = await fixture.LoginAtAsync(test.Tenant, test.Clock.Now);
        var owner = await fixture.LoginAtAsync(test.Landlord, test.Clock.Now);

        // Different move-in dates keep both issuers' invitations distinct for the same recipient.
        var old = await InviteAsync(Tenants, tenant, test.Tenant.Id, start.AddDays(3));
        var retained = await InviteAsync(Landlords, owner, test.Landlord.Id, start.AddDays(4));
        var token = await fixture.LoginAtAsync(recipient, test.Clock.Now);
        var hint = await CheckAvailableAsync(old);
        var invitations = await test.RowsAsync<OccupancyInvitationRow>();
        Assert.Equal(2, invitations.Count);

        await ApplyTransferAsync(test.Tenant, incoming, start.AddDays(1));
        await ApplyTransferAsync(incoming, test.Tenant, start.AddDays(2));
        token = await fixture.LoginAtAsync(recipient, test.Clock.Now);

        const string unavailable = "notification_target_unavailable";
        await SendInvitationRequestAsync(client, $"{Tenants}/occupancy-invitations/{old.TargetId}",
            token, HttpStatusCode.NotFound, "contract_not_found");
        await SendInvitationRequestAsync(client, $"/api/notifications/{old.Id}/resolve",
            token, HttpStatusCode.NotFound, unavailable);
        await SendInvitationRequestAsync(client, $"/api/notifications/{old.Id}/confirm-opened",
            token, HttpStatusCode.NotFound, unavailable, new { hint });
        Assert.Equal("contract_not_found", Text(await ConfirmAsync(old, HttpStatusCode.NotFound), "code"));
        Assert.Empty(await test.RowsAsync<ContractOccupant>());
        Assert.Equivalent(invitations, await test.RowsAsync<OccupancyInvitationRow>(), strict: true);
        var unchanged = await test.RowsAsync<NotificationRow>();
        Assert.DoesNotContain(unchanged, row => row.Type == NotificationKind.OccupantChanged);
        Assert.Null(Assert.Single(unchanged, row => row.Id == old.Id).ReadAt);
        Assert.Null(Assert.Single(unchanged, row => row.Id == retained.Id).ReadAt);

        var ownerHint = await CheckAvailableAsync(retained);
        var opened = await SendInvitationRequestAsync(client, $"/api/notifications/{retained.Id}/confirm-opened",
            token, HttpStatusCode.OK, body: new { hint = ownerHint });
        var notices = await test.RowsAsync<NotificationRow>();
        Assert.Null(Assert.Single(notices, row => row.Id == old.Id).ReadAt);
        Assert.Equal(opened.GetProperty("readAt").GetDateTimeOffset(), Assert.Single(notices, row => row.Id == retained.Id).ReadAt);

        var expected = new ContractOccupant(ownerHint.GetProperty("id").GetGuid(), test.Id, recipient.Id,
            start.AddDays(4), null, test.Clock.Now);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var confirmed = await ConfirmAsync(retained, HttpStatusCode.OK);
            Assert.Equal(expected.Id, confirmed.GetProperty("occupancyId").GetGuid());
            Assert.Equal(expected, Assert.Single(await test.RowsAsync<ContractOccupant>()));
            var changed = Assert.Single(await test.RowsAsync<NotificationRow>(),
                row => row.Type == NotificationKind.OccupantChanged);
            Assert.Equal(expected.Id, changed.TargetId);
            Assert.Equal(recipient.Id, changed.RecipientUserId);
        }

        async Task<JsonElement> ConfirmAsync(NotificationRow notice, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/occupancy-invitations/{notice.TargetId}/confirm");
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<NotificationRow> InviteAsync(string path, string bearer, Guid issuer, DateOnly moveInDate)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/{test.Id}/occupancy-invitations")
            {
                Content = JsonContent.Create(new { userId = recipient.Id, moveInDate })
            };
            request.Headers.Authorization = new("Bearer", bearer);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var invitation = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>(), row => row.IssuerId == issuer);
            var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row =>
                row.Type == NotificationKind.OccupantInvited && row.TargetId == invitation.Id);
            Assert.Equal(recipient.Id, notice.RecipientUserId);
            Assert.Null(notice.ReadAt);
            return notice;
        }

        async Task<JsonElement> CheckAvailableAsync(NotificationRow notice)
        {
            var resolved = await SendInvitationRequestAsync(client, $"/api/notifications/{notice.Id}/resolve",
                token, HttpStatusCode.OK);
            Assert.Equal("available", Text(resolved, "status"));
            var target = resolved.GetProperty("hint");
            Assert.Equal("occupancy-invitation", Text(target, "type"));
            Assert.Equal(notice.TargetId, target.GetProperty("id").GetGuid());
            var detail = await SendInvitationRequestAsync(client, $"{Tenants}/occupancy-invitations/{notice.TargetId}",
                token, HttpStatusCode.OK);
            Assert.Equal(notice.TargetId, detail.GetProperty("invitationId").GetGuid());
            return target;
        }

        async Task ApplyTransferAsync(RentalPostgresFixture.Account from, RentalPostgresFixture.Account to, DateOnly day)
        {
            var transfer = new TenantTransfer(to.Id, day, new(0, 8_000_000m, 0), []);
            // Rentals.Start follows the fixture clock, which advances after the first transfer.
            var draft = await test.DraftAsync(day.DayNumber - fixture.Start.DayNumber, new(Transfer: transfer));
            Assert.NotNull(draft);
            await test.SignedAsync(draft, from, to, test.Landlord);
            test.GoTo(day);
            var applied = Assert.Single(await test.ApplyDueAsync());
            Assert.Equal((draft.Id, AppendixStatus.Applied), (applied.Id, applied.Status));
            Assert.Equal(to.Id, (await test.ContractAsync())!.PrimaryTenantUserId);
        }
    }

    private static async Task<JsonElement> SendInvitationRequestAsync(HttpClient client, string path, string bearer,
        HttpStatusCode expected, string? error = null, object? body = null)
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
