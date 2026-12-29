using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReceiptFloorsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Func<Task<HttpClient>> restart, string owner, string tenant)
    {
        const decimal landlordReceived = 500_000m, tenantReceived = 1_000_000m;
        var total = sample.Confirmed.Amount;
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var fifth = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 4,
            landlordAmount = landlordReceived,
            evidenceReference = "fixture/key-05"
        };
        var sixth = fifth with
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 5,
            landlordAmount = total - tenantReceived,
            evidenceReference = "fixture/key-06"
        };

        JsonElement saved;
        using (var client = await restart())
        {
            var fourth = await SuccessAsync(client, ownerPath, owner);
            await CheckBothAsync(client, fourth, 4, 2_000_000m, true);
            var before = await RequestCountAsync();
            Assert.Equal(6, before);
            foreach (var invalid in new[]
            {
                fifth with { landlordAmount = landlordReceived - 0.01m },
                sixth with { expectedRevision = 4, landlordAmount = total - tenantReceived + 0.01m }
            })
            {
                using var response = await SendAsync(client, ownerPath, owner, invalid);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("contract_proposal_below_minimum", problem.GetProperty("code").GetString());
                Assert.Equal(landlordReceived, problem.GetProperty("landlordMinimum").GetDecimal());
                Assert.Equal(tenantReceived, problem.GetProperty("tenantMinimum").GetDecimal());
                var title = problem.GetProperty("title").GetString();
                Assert.NotNull(title);
                Assert.Matches(@"\b500[.,\s]?000\b", title);
                Assert.Matches(@"\b1[.,\s]?000[.,\s]?000\b", title);
                Assert.Equal(before, await RequestCountAsync());
                await CheckBothAsync(client, fourth, 4, 2_000_000m, true);
            }

            await CheckReceiptDisputeAsync(fixture, sample, client, owner, tenant, fourth.GetProperty("proposalId").GetGuid());
        }
        using (var client = await restart())
        {
            saved = await SuccessAsync(client, ownerPath, owner, fifth);
            Assert.Equal(7, await RequestCountAsync());
            await CheckBothAsync(client, saved, 5, fifth.landlordAmount, false);
        }

        using var restarted = await restart();
        await CheckBothAsync(restarted, saved, 5, fifth.landlordAmount, false);
        var latest = await SuccessAsync(restarted, ownerPath, owner, sixth);
        await CheckBothAsync(restarted, latest, 6, sixth.landlordAmount, false);
        var count = await RequestCountAsync();
        Assert.Equal(8, count);

        var refund = new
        {
            requestId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
                SELECT "RequestId" AS "Value" FROM "SampleProposalRequests"
                WHERE "ContractId" = {id} AND "Revision" = 1 AND "ExpectedRevision" = 0
                """).SingleAsync()),
            expectedRevision = 0,
            landlordAmount = 0m,
            evidenceReference = (string?)null
        };
        var firstId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id} AND "Revision" = 1
            """).SingleAsync());
        var replay = await SuccessAsync(restarted, ownerPath, owner, refund);
        Assert.Equal(firstId, replay.GetProperty("proposalId").GetGuid());
        Assert.Equal(id, replay.GetProperty("contractId").GetGuid());
        Assert.Equal(1, replay.GetProperty("revision").GetInt32());
        Assert.Equal(0m, replay.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(total, replay.GetProperty("tenantAmount").GetDecimal());
        Assert.Null(replay.GetProperty("evidenceReference").GetString());
        Assert.True(replay.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal(count, await RequestCountAsync());
        await CheckBothAsync(restarted, latest, 6, sixth.landlordAmount, false);

        var fresh = refund with { requestId = Guid.NewGuid(), expectedRevision = 6 };
        using (var response = await SendAsync(restarted, ownerPath, owner, fresh))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("contract_proposal_below_minimum", problem.GetProperty("code").GetString());
            Assert.Equal(landlordReceived, problem.GetProperty("landlordMinimum").GetDecimal());
            Assert.Equal(tenantReceived, problem.GetProperty("tenantMinimum").GetDecimal());
        }
        Assert.Equal(count, await RequestCountAsync());
        await CheckBothAsync(restarted, latest, 6, sixth.landlordAmount, false);

        Assert.True(JsonElement.DeepEquals(saved, await SuccessAsync(restarted, ownerPath, owner, fifth)));
        foreach (var conflict in new[]
        {
            fifth with { expectedRevision = 6 },
            fifth with { landlordAmount = landlordReceived - 0.01m },
            fifth with { evidenceReference = sixth.evidenceReference }
        })
            await ProblemAsync(await SendAsync(restarted, ownerPath, owner, conflict), 409, "contract_proposal_unavailable");
        Assert.Equal(count, await RequestCountAsync());
        await CheckBothAsync(restarted, latest, 6, sixth.landlordAmount, false);

        Task<int> RequestCountAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" WHERE "ContractId" = {id}
            """).SingleAsync());

        async Task CheckBothAsync(HttpClient client, JsonElement proposal, int revision, decimal landlord, bool confirmed)
        {
            var proposalId = proposal.GetProperty("proposalId").GetGuid();
            Assert.Equal(revision, proposal.GetProperty("revision").GetInt32());
            Assert.Equal(landlord, proposal.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(total - landlord, proposal.GetProperty("tenantAmount").GetDecimal());
            foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
            {
                Assert.True(JsonElement.DeepEquals(proposal, await SuccessAsync(client, path, token)));
                var review = await SuccessAsync(client, $"{path}/{proposalId}/review", token);
                Assert.Equal(12, review.EnumerateObject().Count());
                Assert.Equal(id, review.GetProperty("contractId").GetGuid());
                Assert.Equal(proposalId, review.GetProperty("proposalId").GetGuid());
                Assert.Equal(revision, review.GetProperty("revision").GetInt32());
                Assert.Equal(confirmed, review.GetProperty("landlordConfirmed").GetBoolean());
                Assert.Equal(confirmed, review.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(review.GetProperty("landlordObjected").GetBoolean());
                Assert.False(review.GetProperty("tenantObjected").GetBoolean());
                Assert.Equal(confirmed ? "Confirmed" : "AwaitingConfirmations", review.GetProperty("responseStatus").GetString());
                Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
                Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
                Assert.True(review.GetProperty("sampleOnly").GetBoolean());
                var amounts = review.GetProperty("amounts");
                Assert.Equal(4, amounts.EnumerateObject().Count());
                Assert.Equal(landlordReceived, amounts.GetProperty("landlordReceived").GetDecimal());
                Assert.Equal(tenantReceived, amounts.GetProperty("tenantReceived").GetDecimal());
                Assert.Equal(landlord - landlordReceived, amounts.GetProperty("landlordRemaining").GetDecimal());
                Assert.Equal(total - landlord - tenantReceived, amounts.GetProperty("tenantRemaining").GetDecimal());
            }
        }

        static async Task<JsonElement> SuccessAsync(HttpClient client, string path, string token, object? body = null)
        {
            using var response = await SendAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string token, object? body)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
