using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyEndsWithContractAndKeepsHistory()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var fixture = test.Rentals;
        var tenant = await fixture.LoginAtAsync(test.Tenant, test.Clock.Now);
        var recipient = await fixture.AccountAsync(verified: false);
        var other = await fixture.AccountAsync();
        var end = (await test.ContractAsync())!.EndDate;
        using var invite = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/{test.Id}/occupancy-invitations")
        {
            Content = JsonContent.Create(new { userId = recipient.Id, moveInDate = fixture.Start })
        };
        invite.Headers.Authorization = new("Bearer", tenant);
        using var response = await client.SendAsync(invite);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var id = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()).Id;
        var confirm = $"{Tenants}/occupancy-invitations/{id}/confirm";
        var stay = $"{Tenants}/occupancies/{id}";
        var first = await SendAsync(HttpMethod.Post, confirm, recipient.Token);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("moveOutDate").ValueKind);
        var open = new ContractOccupant(id, test.Id, recipient.Id, fixture.Start, null, test.Clock.Now);
        Assert.Equal(open, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var confirmation = Assert.Single(await ChangesAsync());
        Assert.Null(confirmation.ReadAt);

        test.GoTo(end.AddDays(1));
        var before = (await test.ContractAsync())!;
        Assert.NotNull(before.SigningDeadlineAt);
        var deadline = before.SigningDeadlineAt.Value;
        var shifted = deadline.AddHours(1);
        try
        {
            await SetDeadlineAsync(shifted);
            Assert.Empty(await test.ApplyDueAsync());
            Assert.Equal(before with { SigningDeadlineAt = shifted }, await test.ContractAsync());
            Assert.Equal(open, Assert.Single(await test.RowsAsync<ContractOccupant>()));
            Assert.Equal(confirmation.Id, Assert.Single(await ChangesAsync()).Id);
        }
        finally
        {
            await SetDeadlineAsync(deadline);
        }

        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await test.ContractAsync())!.Status);
        var closed = open with { MoveOutDate = end };
        Assert.Equal(closed, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var changes = await ChangesAsync();
        Assert.Single(changes, row => row.Id == confirmation.Id);
        var closure = Assert.Single(changes, row => row.Id != confirmation.Id);
        Assert.Null(closure.ReadAt);
        var noticeIds = (await test.RowsAsync<NotificationRow>()).Select(row => row.Id).Order().ToArray();

        Assert.Empty(await test.ApplyDueAsync());
        var token = await fixture.LoginAtAsync(recipient, test.Clock.Now);
        var outsider = await fixture.LoginAtAsync(other, test.Clock.Now);
        var resolve = $"/api/notifications/{closure.Id}/resolve";
        await SendAsync(HttpMethod.Get, resolve, outsider, "notification_target_unavailable");
        var resolved = await SendAsync(HttpMethod.Get, resolve, token);
        Assert.Equal("available", Text(resolved, "status"));
        Assert.Equal("tenant", Text(resolved, "workspace"));
        var hint = resolved.GetProperty("hint");
        Assert.Equal("occupancy", Text(hint, "type"));
        Assert.Equal(id, hint.GetProperty("id").GetGuid());
        var opened = $"/api/notifications/{closure.Id}/confirm-opened";
        await SendAsync(HttpMethod.Post, opened, outsider, "notification_target_unavailable", new { hint });
        await AssertNoticesAsync(null);

        foreach (var (method, path) in new[] { (HttpMethod.Get, stay), (HttpMethod.Post, confirm) })
        {
            await SendAsync(method, path, outsider, "contract_not_found");
            var detail = await SendAsync(method, path, token);
            Assert.Equal(id, detail.GetProperty("occupancyId").GetGuid());
            Assert.Equal(test.Id, detail.GetProperty("contractId").GetGuid());
            Assert.Equal(open.CreatedAt, detail.GetProperty("createdAt").GetDateTimeOffset());
            Assert.Equal(open.MoveInDate, detail.GetProperty("moveInDate").Deserialize<DateOnly>());
            Assert.Equal(end, detail.GetProperty("moveOutDate").Deserialize<DateOnly>());
        }

        await AssertNoticesAsync(null);
        test.Clock.Now = test.Clock.Now.AddSeconds(1);
        var readAt = test.Clock.Now;
        await ConfirmOpenedAsync();
        test.Clock.Now = readAt.AddSeconds(1);
        await ConfirmOpenedAsync();

        Assert.Equal(closed, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        Assert.Equal(changes.Select(row => row.Id).Order(), (await ChangesAsync()).Select(row => row.Id).Order());

        async Task ConfirmOpenedAsync()
        {
            var result = await SendAsync(HttpMethod.Post, opened, token, body: new { hint });
            Assert.Equal("readAt", Assert.Single(result.EnumerateObject()).Name);
            Assert.Equal(readAt, result.GetProperty("readAt").GetDateTimeOffset());
            await AssertNoticesAsync(readAt);
        }

        async Task AssertNoticesAsync(DateTimeOffset? expectedReadAt)
        {
            var rows = await test.RowsAsync<NotificationRow>();
            Assert.Equal(noticeIds, rows.Select(row => row.Id).Order());
            Assert.Equivalent(confirmation, Assert.Single(rows, row => row.Id == confirmation.Id), strict: true);
            Assert.Equal(expectedReadAt, Assert.Single(rows, row => row.Id == closure.Id).ReadAt);
        }

        async Task SetDeadlineAsync(DateTimeOffset value) =>
            Assert.Equal(1, await fixture.QueryAsync(db => db.Set<RentalContractRow>()
                .Where(row => row.RentalRequestId == test.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.SigningDeadlineAt, value))));

        async Task<NotificationRow[]> ChangesAsync()
        {
            var rows = (await test.RowsAsync<NotificationRow>())
                .Where(row => row.Type == NotificationKind.OccupantChanged).ToArray();
            Assert.All(rows, row =>
            {
                Assert.Equal(recipient.Id, row.RecipientUserId);
                Assert.Equal(NotificationWorkspace.Tenant, row.Workspace);
                Assert.Equal(id, row.TargetId);
            });
            return rows;
        }

        async Task<JsonElement> SendAsync(HttpMethod method, string path, string bearer, string? error = null,
            object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            request.Headers.Authorization = new("Bearer", bearer);
            using var result = await client.SendAsync(request);
            Assert.Equal(error is null ? HttpStatusCode.OK : HttpStatusCode.NotFound, result.StatusCode);
            Assert.True(result.Headers.CacheControl?.NoStore);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            if (error is not null)
                Assert.Equal(error, Text(json, "code"));
            return json;
        }
    }
}
