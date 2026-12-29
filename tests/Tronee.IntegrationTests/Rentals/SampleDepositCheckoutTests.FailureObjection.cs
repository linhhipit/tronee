using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFailureObjectionAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string tenant, Guid proposal, Guid requestId)
    {
        var id = sample.Key.DepositId;
        var path = $"/api/contracts/{id}/sample-deposit-proposals/{proposal}";
        var previous = await RequestsAsync();
        if (previous.Count == 0)
        {
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 1 AND count(*) FILTER (WHERE "Status" = 'Pending' AND "Revision" = 6
                    AND "ProposalId" = {proposal} AND "RecipientId" = {sample.Owner.Id} AND "Amount" = 250000) = 1
                    AND (SELECT count(*) FROM "SampleConfirmations" WHERE "ContractId" = {id}
                        AND "Revision" = 6 AND "ProposalId" = {proposal}) = 2 AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                """).SingleAsync()));
        }
        else
            Assert.Equal(requestId, Assert.Single(previous));

        var before = await NoticesAsync();
        using var response = await ReceiptRequestAsync(client, $"{path}/objections", tenant,
            new { requestId, expectedRevision = 6, reason = "Đề nghị kiểm tra khoản chi cho chủ nhà" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, result.GetProperty("contractId").GetGuid());
        Assert.Equal(proposal, result.GetProperty("proposalId").GetGuid());
        Assert.Equal(6, result.GetProperty("revision").GetInt32());
        Assert.True(result.GetProperty("tenantObjected").GetBoolean());
        Assert.False(result.GetProperty("landlordObjected").GetBoolean());
        Assert.True(result.GetProperty("sampleOnly").GetBoolean());

        Assert.Equal(requestId, Assert.Single(await RequestsAsync()));
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 1 AND count(*) FILTER (WHERE "Side" = 'Tenant' AND "Actor" = {sample.Tenant.Id}
                AND "ProposalId" = {proposal}) = 1 AS "Value"
            FROM "SampleObjections" WHERE "ContractId" = {id} AND "Revision" = 6
            """).SingleAsync()));

        var after = await NoticesAsync();
        Assert.Empty(before.Keys.Except(after.Keys));
        var added = after.Keys.Except(before.Keys).Select(key => after[key]).Order();
        if (previous.Count == 0)
            Assert.Equal(new[] { sample.Owner.Id, sample.Tenant.Id }.Order(), added);
        else
            Assert.Empty(added);

        using var read = await ReceiptRequestAsync(client, $"{path}/review", tenant);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var review = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
        Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
        Assert.Equal("Disputed", review.GetProperty("responseStatus").GetString());
        Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
        Assert.Equal("Pending", review.GetProperty("inFlight").GetProperty("status").GetString());

        if (previous.Count == 0)
        {
            var owner = await fixture.LoginAtAsync(sample.Owner, fixture.Clock.Now);
            var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
            var count = await RequestCountAsync();
            using var rejected = await ReceiptRequestAsync(client, ownerPath, owner, new
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 6,
                landlordAmount = 6_000_000m,
                evidenceReference = "fixture/key-07"
            });
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("contract_proposal_unavailable", problem.GetProperty("code").GetString());
            Assert.False(problem.TryGetProperty("landlordMinimum", out _));
            Assert.False(problem.TryGetProperty("tenantMinimum", out _));
            Assert.Equal(count, await RequestCountAsync());
        }

        Task<int> RequestCountAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" WHERE "ContractId" = {id}
            """).SingleAsync());

        Task<List<Guid>> RequestsAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "RequestId" AS "Value" FROM "SampleObjectionRequests"
            WHERE "ContractId" = {id} AND "Revision" = 6
            """).ToListAsync());

        Task<Dictionary<Guid, Guid>> NoticesAsync() => fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.Type == NotificationKind.DepositObjected && row.TargetId == id)
            .ToDictionaryAsync(row => row.Id, row => row.RecipientUserId));
    }
}
