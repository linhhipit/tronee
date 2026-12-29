using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFailureFloorAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        const decimal landlordReceived = 500_000m, tenantReceived = 1_000_000m;
        var id = sample.Key.DepositId;
        var total = sample.Confirmed.Amount;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var sixth = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id} AND "Revision" = 6
            """).SingleAsync());
        var change = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 6,
            landlordAmount = landlordReceived - 0.01m,
            evidenceReference = "fixture/key-07"
        };

        using var rejected = await ReceiptRequestAsync(client, ownerPath, owner, change);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("contract_proposal_below_minimum", problem.GetProperty("code").GetString());
        Assert.Equal(landlordReceived, problem.GetProperty("landlordMinimum").GetDecimal());
        Assert.Equal(tenantReceived, problem.GetProperty("tenantMinimum").GetDecimal());
        await CheckReviewsAsync(sixth, 6, total - tenantReceived, true);

        using var accepted = await ReceiptRequestAsync(client, ownerPath, owner, change with { landlordAmount = landlordReceived });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var proposal = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        var seventh = proposal.GetProperty("proposalId").GetGuid();
        Assert.NotEqual(sixth, seventh);
        Assert.Equal(id, proposal.GetProperty("contractId").GetGuid());
        Assert.Equal(7, proposal.GetProperty("revision").GetInt32());
        Assert.Equal(landlordReceived, proposal.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(total - landlordReceived, proposal.GetProperty("tenantAmount").GetDecimal());
        await CheckReviewsAsync(seventh, 7, landlordReceived, false);

        async Task CheckReviewsAsync(Guid proposalId, int revision, decimal landlord, bool disputed)
        {
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 1 AND count(*) FILTER (WHERE "ProposalId" = {sixth} AND "Status" = 'Failed'
                    AND "RecipientId" = {sample.Owner.Id} AND "Fee" = 300 AND "ReceiptId" IS NULL) = 1
                    AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 3 AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                """).SingleAsync()));

            foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
            {
                using var read = await ReceiptRequestAsync(client, $"{path}/{proposalId}/review", token);
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                var review = await read.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(12, review.EnumerateObject().Count());
                Assert.Equal(id, review.GetProperty("contractId").GetGuid());
                Assert.Equal(proposalId, review.GetProperty("proposalId").GetGuid());
                Assert.Equal(revision, review.GetProperty("revision").GetInt32());
                Assert.Equal(disputed, review.GetProperty("landlordConfirmed").GetBoolean());
                Assert.Equal(disputed, review.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(review.GetProperty("landlordObjected").GetBoolean());
                Assert.Equal(disputed, review.GetProperty("tenantObjected").GetBoolean());
                Assert.Equal(disputed ? "Disputed" : "AwaitingConfirmations", review.GetProperty("responseStatus").GetString());
                Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
                Assert.True(review.GetProperty("sampleOnly").GetBoolean());
                Assert.False(review.TryGetProperty("inFlight", out _));
                var amounts = review.GetProperty("amounts");
                Assert.Equal(4, amounts.EnumerateObject().Count());
                Assert.Equal(landlordReceived, amounts.GetProperty("landlordReceived").GetDecimal());
                Assert.Equal(tenantReceived, amounts.GetProperty("tenantReceived").GetDecimal());
                Assert.Equal(landlord - landlordReceived, amounts.GetProperty("landlordRemaining").GetDecimal());
                Assert.Equal(total - landlord - tenantReceived, amounts.GetProperty("tenantRemaining").GetDecimal());
            }
        }
    }
}
