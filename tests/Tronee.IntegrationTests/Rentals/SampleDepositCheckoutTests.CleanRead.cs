using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckCleanReadAsync(ObservedCheckout sample, HttpClient client, string owner,
        string tenant, Guid proposal, decimal landlordAmount, decimal landlordReceived, decimal tenantReceived,
        string? pendingSide)
    {
        const decimal deposit = 8_000_000m;
        var landlordRemaining = landlordAmount - landlordReceived;
        var tenantRemaining = deposit - landlordAmount - tenantReceived;
        var received = landlordReceived + tenantReceived;
        var payoutStatus = received switch
        {
            0m => "NotStarted",
            deposit => "Paid",
            _ => "PartiallyPaid"
        };

        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            using var response = await ReceiptRequestAsync(client, $"{path}/{proposal}/review", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            var fieldCount = 11 + (received == 0m ? 0 : 1) + (pendingSide is null ? 0 : 1);
            Assert.Equal(fieldCount, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(1, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal(payoutStatus, review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            if (received == 0m)
            {
                Assert.False(review.TryGetProperty("amounts", out _));
            }
            else
            {
                var amounts = review.GetProperty("amounts");
                Assert.Equal(4, amounts.EnumerateObject().Count());
                Assert.Equal(landlordReceived, amounts.GetProperty("landlordReceived").GetDecimal());
                Assert.Equal(tenantReceived, amounts.GetProperty("tenantReceived").GetDecimal());
                Assert.Equal(landlordRemaining, amounts.GetProperty("landlordRemaining").GetDecimal());
                Assert.Equal(tenantRemaining, amounts.GetProperty("tenantRemaining").GetDecimal());
            }

            if (pendingSide is null)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var pendingAmount = pendingSide switch
            {
                "Landlord" => landlordRemaining,
                "Tenant" => tenantRemaining,
                _ => throw new ArgumentOutOfRangeException(nameof(pendingSide))
            };
            Assert.True(pendingAmount > 0m);
            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal(pendingSide, attempt.GetProperty("side").GetString());
            Assert.Equal(pendingAmount, attempt.GetProperty("amount").GetDecimal());
            Assert.Equal("Pending", attempt.GetProperty("status").GetString());
        }
    }
}
