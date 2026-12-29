using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckDualReadAsync(ObservedCheckout sample, HttpClient client, string owner,
        string tenant, Guid proposal, int revision, string? inFlight, bool objected, bool paid)
    {
        Assert.InRange(revision, 1, 2);
        Assert.True(inFlight is null or "Pending" or "Unknown");
        if (paid)
        {
            Assert.Equal(2, revision);
            Assert.Null(inFlight);
        }

        var id = sample.Key.DepositId;
        var landlordAmount = revision == 1 ? 3_000_000m : 4_000_000m;
        var tenantAmount = 8_000_000m - landlordAmount;
        foreach (var (path, token) in new[] { ($"/api/landlord/contracts/{id}", owner), ($"/api/contracts/{id}", tenant) })
        {
            var proposalPath = $"{path}/sample-deposit-proposals";
            using var proposalResponse = await ReceiptRequestAsync(client, proposalPath, token);
            Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);
            var latest = await proposalResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(9, latest.EnumerateObject().Count());
            Assert.Equal(landlordAmount, latest.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(tenantAmount, latest.GetProperty("tenantAmount").GetDecimal());
            Assert.True(latest.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, latest.GetProperty("revision").GetInt32());
            Assert.Equal("Completed", latest.GetProperty("contractStatus").GetString());

            var reviewPath = $"{proposalPath}/{proposal}/review";
            using var response = await ReceiptRequestAsync(client, reviewPath, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(inFlight is null ? 12 : 13, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.Equal(objected && revision == 1, review.GetProperty("landlordObjected").GetBoolean());
            Assert.Equal(objected && revision == 2, review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal(objected ? "Disputed" : "Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal(paid ? "Paid" : "PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            var amounts = review.GetProperty("amounts");
            Assert.Equal(4, amounts.EnumerateObject().Count());
            Assert.Equal(landlordAmount, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(0m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(paid ? 4_000_000m : 0m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(paid ? 0m : tenantAmount, amounts.GetProperty("tenantRemaining").GetDecimal());

            if (inFlight is null)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal("Tenant", attempt.GetProperty("side").GetString());
            Assert.Equal(tenantAmount, attempt.GetProperty("amount").GetDecimal());
            Assert.Equal(inFlight, attempt.GetProperty("status").GetString());
        }
    }
}
