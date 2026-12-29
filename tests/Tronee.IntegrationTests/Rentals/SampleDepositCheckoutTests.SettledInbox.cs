using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckSettledInboxAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, int revision)
    {
        var id = sample.Key.DepositId;
        var rows = await fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.Type == NotificationKind.DepositSettled && row.TargetId == id).ToListAsync());
        Assert.Equal(2, rows.Count);

        await CheckWorkspaceAsync(NotificationWorkspace.Landlord, sample.Owner.Id, owner, tenant, $"/api/landlord/contracts/{id}");
        await CheckWorkspaceAsync(NotificationWorkspace.Tenant, sample.Tenant.Id, tenant, owner, $"/api/contracts/{id}");

        async Task CheckWorkspaceAsync(NotificationWorkspace role, Guid recipient, string token, string other, string contract)
        {
            var row = Assert.Single(rows, item => item.RecipientUserId == recipient);
            Assert.Equal(role, row.Workspace);
            var workspace = role.ToString().ToLowerInvariant();
            var inbox = $"/api/notifications?workspace={workspace}&limit=100";
            var page = await SuccessAsync(inbox, token);
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
            var notice = Assert.Single(page.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("kind").GetString() == "deposit-settled");
            Assert.Equal(row.Id, notice.GetProperty("id").GetGuid());
            Assert.Equal(workspace, notice.GetProperty("workspace").GetString());
            Assert.Equal("rental", notice.GetProperty("context").GetString());
            Assert.Equal(JsonValueKind.Null, notice.GetProperty("readAt").ValueKind);
            Assert.False(notice.TryGetProperty("hint", out _));

            var resolve = $"/api/notifications/{row.Id}/resolve";
            var confirm = $"/api/notifications/{row.Id}/confirm-opened";
            var resolved = await SuccessAsync(resolve, token);
            Assert.Equal("available", resolved.GetProperty("status").GetString());
            Assert.Equal(workspace, resolved.GetProperty("workspace").GetString());
            var hint = resolved.GetProperty("hint");
            Assert.Equal("deposit", hint.GetProperty("type").GetString());
            Assert.Equal(id, hint.GetProperty("id").GetGuid());

            var proposals = $"{contract}/sample-deposit-proposals";
            var latest = await SuccessAsync(proposals, token);
            Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, latest.GetProperty("revision").GetInt32());
            var review = await SuccessAsync($"{proposals}/{proposal}/review", token);
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, review.GetProperty("revision").GetInt32());
            Assert.Equal("Paid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            const string unavailable = "notification_target_unavailable";
            if (revision == 8)
            {
                var original = await fixture.QueryAsync(db => db.Database.SqlQuery<DateTimeOffset>($"""
                    SELECT "SettledAt" AS "Value" FROM "SampleSettlements"
                    WHERE "DepositId" = {id} AND "ProposalId" = {proposal} AND "Revision" = 8 AND "SettledAt" IS NOT NULL
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """).SingleAsync());
                var shifted = original.AddSeconds(1);
                await ChangeSettledAtAsync(original, shifted);
                try
                {
                    await ProblemAsync(await ReceiptRequestAsync(client, confirm, token, new { hint }), 404, unavailable);
                    Assert.Equal(JsonValueKind.Null, (await ReadAtAsync()).ValueKind);
                }
                finally
                {
                    await ChangeSettledAtAsync(shifted, original);
                }
            }

            await ProblemAsync(await ReceiptRequestAsync(client, resolve, other), 404, unavailable);
            await ProblemAsync(await ReceiptRequestAsync(client, confirm, other, new { hint }), 404, unavailable);
            var wrong = new { type = "handover", id };
            await ProblemAsync(await ReceiptRequestAsync(client, confirm, token, new { hint = wrong }), 404, unavailable);
            var wrongId = new { type = "deposit", id = Guid.NewGuid() };
            await ProblemAsync(await ReceiptRequestAsync(client, confirm, token, new { hint = wrongId }), 404, unavailable);
            Assert.Equal(JsonValueKind.Null, (await ReadAtAsync()).ValueKind);

            var opened = await SuccessAsync(confirm, token, new { hint });
            var readAt = opened.GetProperty("readAt").GetDateTimeOffset();
            Assert.Equal(readAt, (await ReadAtAsync()).GetDateTimeOffset());
            var now = fixture.Clock.Now;
            try
            {
                fixture.Clock.Now = now.AddSeconds(1);
                var replay = await SuccessAsync(confirm, token, new { hint });
                Assert.Equal(readAt, replay.GetProperty("readAt").GetDateTimeOffset());
                Assert.Equal(readAt, (await ReadAtAsync()).GetDateTimeOffset());
            }
            finally
            {
                fixture.Clock.Now = now;
            }

            async Task<JsonElement> ReadAtAsync()
            {
                var current = await SuccessAsync(inbox, token);
                return current.GetProperty("items").EnumerateArray()
                    .Single(item => item.GetProperty("id").GetGuid() == row.Id).GetProperty("readAt");
            }
        }

        async Task ChangeSettledAtAsync(DateTimeOffset from, DateTimeOffset to) =>
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "SampleSettlements" SET "SettledAt" = {to}
                WHERE "DepositId" = {id} AND "ProposalId" = {proposal} AND "Revision" = 8 AND "SettledAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await ReceiptRequestAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
