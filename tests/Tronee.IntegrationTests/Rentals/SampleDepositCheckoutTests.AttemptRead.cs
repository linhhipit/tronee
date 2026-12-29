using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptReadAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, string? status, bool disputed, bool succeeded,
        bool invoiceDisputed = false)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var landlordReceived = succeeded ? 750_000m : 500_000m;

        if (status is not null)
        {
            Task<int> RequestCountAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" WHERE "ContractId" = {id}
                """).SingleAsync());

            var before = await RequestCountAsync();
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

            foreach (var (amount, evidence) in new[] { (6_000_000m, "fixture/key-07"), (0m, (string?)null) })
            {
                var fresh = refund with
                {
                    requestId = Guid.NewGuid(),
                    expectedRevision = 6,
                    landlordAmount = amount,
                    evidenceReference = evidence
                };
                using var response = await ReceiptRequestAsync(client, ownerPath, owner, fresh);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("contract_proposal_unavailable", problem.GetProperty("code").GetString());
                Assert.False(problem.TryGetProperty("landlordMinimum", out _));
                Assert.False(problem.TryGetProperty("tenantMinimum", out _));
                Assert.Equal(before, await RequestCountAsync());
            }

            using var replay = await ReceiptRequestAsync(client, ownerPath, owner, refund);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var original = await replay.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(9, original.EnumerateObject().Count());
            Assert.Equal(firstId, original.GetProperty("proposalId").GetGuid());
            Assert.Equal(id, original.GetProperty("contractId").GetGuid());
            Assert.Equal(1, original.GetProperty("revision").GetInt32());
            Assert.Equal(0m, original.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(sample.Confirmed.Amount, original.GetProperty("tenantAmount").GetDecimal());
            Assert.Null(original.GetProperty("evidenceReference").GetString());
            Assert.True(original.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(before, await RequestCountAsync());
        }

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            if (status is not null)
            {
                using var current = await ReceiptRequestAsync(client, path, token);
                Assert.Equal(HttpStatusCode.OK, current.StatusCode);
                var latest = await current.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(9, latest.EnumerateObject().Count());
                Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
                Assert.Equal(6, latest.GetProperty("revision").GetInt32());
            }

            using var response = await ReceiptRequestAsync(client, $"{path}/{proposal}/review", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(status is null ? 12 : 13, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(6, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.Equal(disputed, review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal(disputed ? "Disputed" : "Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal(invoiceDisputed ? "Disputed" : "Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            var amounts = review.GetProperty("amounts");
            Assert.Equal(4, amounts.EnumerateObject().Count());
            Assert.Equal(landlordReceived, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(7_000_000m - landlordReceived, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(1_000_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(0m, amounts.GetProperty("tenantRemaining").GetDecimal());

            if (status is null)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal("Landlord", attempt.GetProperty("side").GetString());
            Assert.Equal(250_000m, attempt.GetProperty("amount").GetDecimal());
            Assert.Contains(status, new[] { "Pending", "Unknown" });
            Assert.Equal(status, attempt.GetProperty("status").GetString());
        }
    }
}
