using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckObjectionInboxAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var rows = await fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.Type == NotificationKind.DepositObjected && row.TargetId == id).ToListAsync());
        Assert.Equal(6, rows.Count);
        foreach (var row in rows)
        {
            CheckText(row.Title);
            CheckText(row.Body);
        }

        await CheckWorkspaceAsync("landlord", sample.Owner.Id, owner, tenant, $"/api/landlord/contracts/{id}");
        await CheckWorkspaceAsync("tenant", sample.Tenant.Id, tenant, owner, $"/api/contracts/{id}");

        async Task CheckWorkspaceAsync(string workspace, Guid recipient, string token, string other, string contract)
        {
            var inbox = $"/api/notifications?workspace={workspace}&limit=100";
            var page = await SuccessAsync(inbox, token);
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
            var notices = page.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("kind").GetString() == "deposit-objected").ToArray();
            Assert.Equal(3, notices.Length);
            Assert.Equal(rows.Where(row => row.RecipientUserId == recipient).Select(row => row.Id).Order(),
                notices.Select(item => item.GetProperty("id").GetGuid()).Order());

            const string unavailable = "notification_target_unavailable";
            var checkAccess = true;
            foreach (var notice in notices)
            {
                Assert.Equal(workspace, notice.GetProperty("workspace").GetString());
                Assert.Equal("rental", notice.GetProperty("context").GetString());
                Assert.Equal(JsonValueKind.Null, notice.GetProperty("readAt").ValueKind);
                Assert.False(notice.TryGetProperty("hint", out _));
                var noticeId = notice.GetProperty("id").GetGuid();
                var resolve = $"/api/notifications/{noticeId}/resolve";
                var confirm = $"/api/notifications/{noticeId}/confirm-opened";
                var resolved = await SuccessAsync(resolve, token);
                Assert.Equal("available", resolved.GetProperty("status").GetString());
                Assert.Equal(workspace, resolved.GetProperty("workspace").GetString());
                var hint = resolved.GetProperty("hint");
                Assert.Equal("deposit", hint.GetProperty("type").GetString());
                Assert.Equal(id, hint.GetProperty("id").GetGuid());

                var proposals = $"{contract}/sample-deposit-proposals";
                var latest = await SuccessAsync(proposals, token);
                Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
                Assert.Equal(3, latest.GetProperty("revision").GetInt32());
                var proposalId = latest.GetProperty("proposalId").GetGuid();
                var state = await SuccessAsync($"{proposals}/{proposalId}/objections", token);
                Assert.Equal(id, state.GetProperty("contractId").GetGuid());
                Assert.Equal(proposalId, state.GetProperty("proposalId").GetGuid());
                Assert.Equal(3, state.GetProperty("revision").GetInt32());
                Assert.True(state.GetProperty("tenantObjected").GetBoolean());
                Assert.True(state.GetProperty("landlordObjected").GetBoolean());

                if (checkAccess)
                {
                    await ProblemAsync(await SendAsync(resolve, other), 404, unavailable);
                    await ProblemAsync(await SendAsync(confirm, other, new { hint }), 404, unavailable);
                    var wrong = new { type = "handover", id };
                    await ProblemAsync(await SendAsync(confirm, token, new { hint = wrong }), 404, unavailable);

                    // An already resolved hint must stop working if the latest proposal becomes unreadable.
                    var replacement = Guid.NewGuid();
                    await ChangeTenantAsync(sample.Tenant.Id, replacement);
                    try
                    {
                        await ProblemAsync(await SendAsync(resolve, token), 404, unavailable);
                        await ProblemAsync(await SendAsync(confirm, token, new { hint }), 404, unavailable);
                    }
                    finally
                    {
                        await ChangeTenantAsync(replacement, sample.Tenant.Id);
                    }
                    checkAccess = false;
                }

                Assert.Equal(JsonValueKind.Null, (await ReadAtAsync(noticeId)).ValueKind);
                var opened = await SuccessAsync(confirm, token, new { hint });
                var readAt = opened.GetProperty("readAt").GetDateTimeOffset();
                Assert.Equal(readAt, (await ReadAtAsync(noticeId)).GetDateTimeOffset());
            }

            async Task<JsonElement> ReadAtAsync(Guid noticeId)
            {
                var current = await SuccessAsync(inbox, token);
                return current.GetProperty("items").EnumerateArray()
                    .Single(item => item.GetProperty("id").GetGuid() == noticeId).GetProperty("readAt");
            }
        }

        async Task ChangeTenantAsync(Guid from, Guid to) =>
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "SampleProposals" SET "TenantId" = {to}
                WHERE "ContractId" = {id} AND "Revision" = 3 AND "TenantId" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

        static void CheckText(string text)
        {
            Assert.False(text.Contains("Cần kiểm tra lại phần cọc mẫu", StringComparison.Ordinal));
            Assert.False(text.Contains("Ý kiến mẫu khác", StringComparison.Ordinal));
        }

        static void CheckContent(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
                CheckText(value.GetString()!);
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                    CheckContent(item);
            else if (value.ValueKind == JsonValueKind.Object)
                foreach (var property in value.EnumerateObject())
                {
                    Assert.NotEqual("reason", property.Name);
                    CheckContent(property.Value);
                }
        }

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await SendAsync(path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            CheckContent(result);
            return result;
        }

        async Task<HttpResponseMessage> SendAsync(string path, string token, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
