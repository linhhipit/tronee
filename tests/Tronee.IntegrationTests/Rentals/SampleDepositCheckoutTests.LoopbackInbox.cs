using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckLoopbackInboxAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal)
    {
        const decimal landlordAmount = 3_000_000m;
        const decimal tenantAmount = 5_000_000m;
        var id = sample.Key.DepositId;
        var rows = await SettledRowsAsync();
        Assert.Equal(2, rows.Count);
        var parties = new[]
        {
            (Role: NotificationWorkspace.Landlord, User: sample.Owner.Id, Token: owner, Contracts: "/api/landlord/contracts"),
            (Role: NotificationWorkspace.Tenant, User: sample.Tenant.Id, Token: tenant, Contracts: "/api/contracts")
        };

        foreach (var (role, user, token, contracts) in parties)
        {
            var row = Assert.Single(rows, item => item.RecipientUserId == user);
            Assert.Equal(role, row.Workspace);
            Assert.Null(row.ReadAt);
            await CheckUnreadAsync(row, token);

            var resolved = await GetAsync($"/api/notifications/{row.Id}/resolve", token);
            Assert.Equal("available", resolved.GetProperty("status").GetString());
            Assert.Equal(role.ToString().ToLowerInvariant(), resolved.GetProperty("workspace").GetString());
            var hint = resolved.GetProperty("hint");
            Assert.Equal("deposit", hint.GetProperty("type").GetString());
            var target = hint.GetProperty("id").GetGuid();
            Assert.Equal(id, target);

            var latest = await GetAsync($"{contracts}/{target}/sample-deposit-proposals", token);
            Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal(1, latest.GetProperty("revision").GetInt32());
            Assert.Equal(landlordAmount, latest.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(tenantAmount, latest.GetProperty("tenantAmount").GetDecimal());
        }

        // Both parties can review the fully paid first revision without marking either notice as read.
        await CheckCleanReadAsync(sample, client, owner, tenant, proposal, landlordAmount, landlordAmount, tenantAmount, null);
        var after = await SettledRowsAsync();
        Assert.Equal(2, after.Count);
        foreach (var (role, user, token, _) in parties)
        {
            var row = Assert.Single(rows, item => item.RecipientUserId == user);
            var stored = Assert.Single(after, item => item.Id == row.Id);
            Assert.Equal(user, stored.RecipientUserId);
            Assert.Equal(role, stored.Workspace);
            Assert.Null(stored.ReadAt);
            await CheckUnreadAsync(stored, token);
        }

        Task<List<NotificationRow>> SettledRowsAsync() => fixture.QueryAsync(db => db.Set<NotificationRow>()
            .AsNoTracking().Where(row => row.Type == NotificationKind.DepositSettled && row.TargetId == id).ToListAsync());

        async Task CheckUnreadAsync(NotificationRow row, string token)
        {
            var workspace = row.Workspace.ToString().ToLowerInvariant();
            var page = await GetAsync($"/api/notifications?workspace={workspace}&limit=100", token);
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
            var notice = Assert.Single(page.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("kind").GetString() == "deposit-settled");
            Assert.Equal(row.Id, notice.GetProperty("id").GetGuid());
            Assert.Equal(workspace, notice.GetProperty("workspace").GetString());
            Assert.Equal("rental", notice.GetProperty("context").GetString());
            Assert.Equal(JsonValueKind.Null, notice.GetProperty("readAt").ValueKind);
            Assert.False(notice.TryGetProperty("hint", out _));
        }

        async Task<JsonElement> GetAsync(string path, string token)
        {
            using var response = await ReceiptRequestAsync(client, path, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
