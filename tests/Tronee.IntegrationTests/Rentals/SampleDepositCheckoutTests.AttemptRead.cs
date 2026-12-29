using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptReadAsync(ObservedCheckout sample, HttpClient client, string owner,
        string tenant, Guid proposal, string? status, bool disputed, bool succeeded)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var landlordReceived = succeeded ? 750_000m : 500_000m;

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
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
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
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

        if (status is not null)
        {
            await ProblemAsync(await ReceiptRequestAsync(client, ownerPath, owner, new
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 6,
                landlordAmount = 6_000_000m,
                evidenceReference = "fixture/key-07"
            }), 409, "contract_proposal_unavailable");
        }
    }
}
