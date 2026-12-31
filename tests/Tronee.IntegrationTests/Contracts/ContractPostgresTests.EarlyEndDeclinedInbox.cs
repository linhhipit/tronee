using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q15_DeclinedNoticesStillOpenTheOriginalProposalAfterReplayAndANewProposal()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var rental = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(rental.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());

        using var client = test.Rentals.NewTestClient();
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var proposals = $"{Landlords}/{test.Id}/early-ends";
        var first = new EarlyEndTerms(Guid.NewGuid(), rental.DesiredStartDate.AddDays(20),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var decline = $"{Tenants}/{test.Id}/early-ends/{first.ProposalId}/decline";
        var existing = (await test.RowsAsync<NotificationRow>()).Select(row => row.Id).ToHashSet();
        var outbox = await OutboxAsync();
        await PostAsync(proposals, landlord, first, HttpStatusCode.Created);
        var firstNotice = Assert.Single(await AddedAsync());
        Assert.Equal(NotificationKind.EarlyEndProposed, firstNotice.Type);
        Assert.Equal("Declined", Text(await PostAsync(decline, tenant), "status"));
        var notices = await DeclinedAsync();
        var initial = await AddedAsync();
        Assert.Equal(3, initial.Length);
        Assert.Equal(2, notices.Length);

        test.Clock.Now = test.Clock.Now.AddSeconds(1);
        Assert.Equal("Declined", Text(await PostAsync(decline, tenant), "status"));
        Assert.Equal(initial.Select(row => row.Id).Order(), (await AddedAsync()).Select(row => row.Id).Order());
        var second = first with { ProposalId = Guid.NewGuid(), EndDate = first.EndDate.AddDays(-1) };
        var created = await PostAsync(proposals, landlord, second, HttpStatusCode.Created);
        Assert.Equal(second.ProposalId, created.GetProperty("proposalId").GetGuid());
        Assert.Equal("Pending", Text(created, "status"));
        Assert.Equal(notices.Select(row => row.Id).Order(), (await DeclinedAsync()).Select(row => row.Id).Order());

        var secondNotice = Assert.Single(await AddedAsync(), row => initial.All(previous => previous.Id != row.Id));
        Assert.Equal(NotificationKind.EarlyEndProposed, secondNotice.Type);
        var firstHint = await ResolveAsync(firstNotice.Id, tenant, "tenant", Tenants, first.ProposalId, "Declined");
        var secondHint = await ResolveAsync(secondNotice.Id, tenant, "tenant", Tenants, second.ProposalId, "Pending");
        await RejectAsync(firstNotice.Id, secondHint);
        await RejectAsync(secondNotice.Id, firstHint);
        var unread = await AddedAsync();
        Assert.Null(Assert.Single(unread, row => row.Id == firstNotice.Id).ReadAt);
        Assert.Null(Assert.Single(unread, row => row.Id == secondNotice.Id).ReadAt);
        await OpenAsync(firstNotice.Id, firstHint);
        Assert.Null(Assert.Single(await AddedAsync(), row => row.Id == secondNotice.Id).ReadAt);
        await OpenAsync(secondNotice.Id, secondHint);

        await CheckAsync(NotificationWorkspace.Landlord, test.Landlord.Id, landlord, "landlord", Landlords);
        await CheckAsync(NotificationWorkspace.Tenant, test.Tenant.Id, tenant, "tenant", Tenants);

        var added = await AddedAsync();
        Assert.Equal(4, added.Length);
        var proposalsForTenant = added.Where(row => row.Type == NotificationKind.EarlyEndProposed).ToArray();
        Assert.Equal(2, proposalsForTenant.Length);
        Assert.All(proposalsForTenant, row => Assert.Equal((test.Tenant.Id, NotificationWorkspace.Tenant),
            (row.RecipientUserId, row.Workspace)));
        Assert.Equal(outbox, await OutboxAsync());

        async Task<Guid[]> OutboxAsync() =>
            (await test.RowsAsync<OutboxMessage>()).Select(row => row.Id).Order().ToArray();

        async Task<NotificationRow[]> AddedAsync() =>
            (await test.RowsAsync<NotificationRow>()).Where(row => !existing.Contains(row.Id)).ToArray();

        async Task<NotificationRow[]> DeclinedAsync() =>
            (await test.RowsAsync<NotificationRow>()).Where(row => row.Type == NotificationKind.EarlyEndDeclined).ToArray();

        async Task CheckAsync(NotificationWorkspace role, Guid recipient, string token, string workspace, string contracts)
        {
            var row = Assert.Single(notices, notice => notice.Workspace == role);
            Assert.Equal(recipient, row.RecipientUserId);
            Assert.Equal(test.Id, row.TargetId);
            Assert.Null(row.ReadAt);
            var page = await test.Rentals.ReadAsync($"/api/notifications?workspace={workspace}&limit=100", token);
            var preview = Assert.Single(page.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == row.Id);
            Assert.Equal("early-end-declined", Text(preview, "kind"));
            Assert.Equal(workspace, Text(preview, "workspace"));
            Assert.Equal("contract", Text(preview, "context"));
            AssertFields(preview, "id", "workspace", "kind", "context", "title", "body", "createdAt", "readAt");
            var copy = Text(preview, "title") + Text(preview, "body");
            Assert.DoesNotContain(first.PaymentPlan, copy);
            Assert.DoesNotContain(first.DepositPlan, copy);

            var hint = await ResolveAsync(row.Id, token, workspace, contracts, first.ProposalId, "Declined");
            var id = hint.GetProperty("id").GetGuid();
            var confirm = $"/api/notifications/{row.Id}/confirm-opened";
            var wrong = new { hint = new { type = "early-end", id, proposalId = second.ProposalId } };
            var error = await PostAsync(confirm, token, wrong, HttpStatusCode.NotFound);
            Assert.Equal("notification_target_unavailable", Text(error, "code"));
            Assert.Null(Assert.Single(await DeclinedAsync(), item => item.Id == row.Id).ReadAt);
            var opened = await PostAsync(confirm, token, new { hint });
            Assert.Equal(opened.GetProperty("readAt").GetDateTimeOffset(),
                Assert.Single(await DeclinedAsync(), item => item.Id == row.Id).ReadAt);
        }

        async Task<JsonElement> ResolveAsync(Guid noticeId, string token, string workspace, string contracts,
            Guid expectedId, string expectedStatus)
        {
            var path = $"/api/notifications/{noticeId}";
            var resolved = await test.Rentals.ReadAsync($"{path}/resolve", token);
            Assert.Equal("available", Text(resolved, "status"));
            Assert.Equal(workspace, Text(resolved, "workspace"));
            var hint = resolved.GetProperty("hint");
            Assert.Equal(["id", "proposalId", "type"],
                hint.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal("early-end", Text(hint, "type"));
            var id = hint.GetProperty("id").GetGuid();
            var proposalId = hint.GetProperty("proposalId").GetGuid();
            Assert.Equal(test.Id, id);
            Assert.Equal(expectedId, proposalId);
            var detail = await test.Rentals.ReadAsync($"{contracts}/{id}/early-ends/{proposalId}", token);
            Assert.Equal(expectedId, detail.GetProperty("proposalId").GetGuid());
            Assert.Equal(expectedStatus, Text(detail, "status"));
            return hint;
        }

        async Task RejectAsync(Guid noticeId, JsonElement hint)
        {
            var error = await PostAsync($"/api/notifications/{noticeId}/confirm-opened", tenant,
                new { hint }, HttpStatusCode.NotFound);
            Assert.Equal("notification_target_unavailable", Text(error, "code"));
        }

        async Task OpenAsync(Guid noticeId, JsonElement hint)
        {
            var opened = await PostAsync($"/api/notifications/{noticeId}/confirm-opened", tenant, new { hint });
            Assert.Equal(opened.GetProperty("readAt").GetDateTimeOffset(),
                Assert.Single(await AddedAsync(), row => row.Id == noticeId).ReadAt);
        }

        async Task<JsonElement> PostAsync(string path, string token, object? body = null,
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Authorization = new("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
