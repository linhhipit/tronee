using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalInboxAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var returnedAt = await fixture.QueryAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == id).Select(row => row.ReturnedAt).SingleAsync());
        Assert.NotNull(returnedAt);

        await CheckWorkspaceAsync("landlord", owner, tenant, $"/api/landlord/contracts/{id}");
        await CheckWorkspaceAsync("tenant", tenant, owner, $"/api/contracts/{id}");

        async Task CheckWorkspaceAsync(string workspace, string token, string other, string contract)
        {
            var inbox = $"/api/notifications?workspace={workspace}&limit=100";
            var page = await SuccessAsync(inbox, token);
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
            await CheckKindAsync("deposit-proposed", "deposit", 3);
            await CheckKindAsync("handover-changed", "handover", 1);

            async Task CheckKindAsync(string kind, string type, int count)
            {
                var notices = page.GetProperty("items").EnumerateArray()
                    .Where(item => item.GetProperty("kind").GetString() == kind).ToArray();
                Assert.Equal(count, notices.Length);
                var checkDenials = true;
                foreach (var notice in notices)
                {
                    Assert.Equal(workspace, notice.GetProperty("workspace").GetString());
                    Assert.Equal(JsonValueKind.Null, notice.GetProperty("readAt").ValueKind);
                    Assert.False(notice.TryGetProperty("hint", out _));
                    var noticeId = notice.GetProperty("id").GetGuid();
                    var path = $"/api/notifications/{noticeId}";
                    var confirm = $"{path}/confirm-opened";
                    var resolved = await SuccessAsync($"{path}/resolve", token);
                    Assert.Equal("available", resolved.GetProperty("status").GetString());
                    Assert.Equal(workspace, resolved.GetProperty("workspace").GetString());
                    var hint = resolved.GetProperty("hint");
                    Assert.Equal(type, hint.GetProperty("type").GetString());
                    Assert.Equal(id, hint.GetProperty("id").GetGuid());

                    if (type == "deposit")
                    {
                        var proposal = await SuccessAsync($"{contract}/sample-deposit-proposals", token);
                        Assert.Equal(id, proposal.GetProperty("contractId").GetGuid());
                        Assert.Equal(3, proposal.GetProperty("revision").GetInt32());
                    }
                    else
                    {
                        var details = await SuccessAsync(contract, token);
                        Assert.Equal(id, details.GetProperty("id").GetGuid());
                        Assert.Equal(returnedAt, details.GetProperty("returnedAt").GetDateTimeOffset());
                    }

                    if (checkDenials)
                    {
                        const string unavailable = "notification_target_unavailable";
                        if (workspace == "tenant" && type == "deposit")
                        {
                            // Confirm must recheck the latest revision even with the exact resolved hint.
                            var otherTenant = Guid.NewGuid();
                            await ChangeTenantAsync(sample.Tenant.Id, otherTenant);
                            try
                            {
                                await ProblemAsync(await SendAsync(confirm, token, new { hint }), 404, unavailable);
                                Assert.Equal(JsonValueKind.Null, (await ReadAtAsync(noticeId)).ValueKind);
                            }
                            finally
                            {
                                await ChangeTenantAsync(otherTenant, sample.Tenant.Id);
                            }
                        }

                        await ProblemAsync(await SendAsync($"{path}/resolve", other), 404, unavailable);
                        await ProblemAsync(await SendAsync(confirm, other, new { hint }), 404, unavailable);
                        var wrong = new { type = type == "deposit" ? "handover" : "deposit", id };
                        await ProblemAsync(await SendAsync(confirm, token, new { hint = wrong }), 404, unavailable);
                        checkDenials = false;
                    }

                    Assert.Equal(JsonValueKind.Null, (await ReadAtAsync(noticeId)).ValueKind);
                    var first = await SuccessAsync(confirm, token, new { hint });
                    var readAt = first.GetProperty("readAt").GetDateTimeOffset();
                    var now = fixture.Clock.Now;
                    try
                    {
                        fixture.Clock.Now = now.AddSeconds(1);
                        var retry = await SuccessAsync(confirm, token, new { hint });
                        Assert.Equal(readAt, retry.GetProperty("readAt").GetDateTimeOffset());
                        Assert.Equal(readAt, (await ReadAtAsync(noticeId)).GetDateTimeOffset());
                    }
                    finally
                    {
                        fixture.Clock.Now = now;
                    }
                }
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

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await SendAsync(path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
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
