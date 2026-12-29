using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFailureReadAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, bool failed)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            using var response = await ReceiptRequestAsync(client, $"{path}/{proposal}/review", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(failed ? 12 : 13, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(6, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.True(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("Disputed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            var amounts = review.GetProperty("amounts");
            Assert.Equal(4, amounts.EnumerateObject().Count());
            Assert.Equal(500_000m, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(6_500_000m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(1_000_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(0m, amounts.GetProperty("tenantRemaining").GetDecimal());

            if (failed)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal("Landlord", attempt.GetProperty("side").GetString());
            Assert.Equal(250_000m, attempt.GetProperty("amount").GetDecimal());
            Assert.Equal("Pending", attempt.GetProperty("status").GetString());
        }

        var status = failed ? "Failed" : "Pending";
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 1 AND count(*) FILTER (
                WHERE "ProposalId" = {proposal} AND "Revision" = 6 AND "RecipientId" = {sample.Owner.Id}
                    AND "Amount" = 250000 AND "Status" = {status} AND "ReceiptId" IS NULL
                    AND CASE WHEN {failed} THEN "Fee" = 300 ELSE "Fee" IS NULL END) = 1
                AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 3 AS "Value"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
            """).SingleAsync()));
    }
}
