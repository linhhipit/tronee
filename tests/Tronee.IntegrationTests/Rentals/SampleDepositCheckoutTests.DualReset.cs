using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<Guid> ResetDualAsync(ObservedCheckout sample, HttpClient client,
        string owner, string tenant, Guid original)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var proposal = await SuccessAsync(ownerPath, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 1,
            landlordAmount = 4_000_000m,
            evidenceReference = "fixture/key-02"
        });
        var proposalId = proposal.GetProperty("proposalId").GetGuid();
        Assert.NotEqual(Guid.Empty, proposalId);
        Assert.NotEqual(original, proposalId);
        CheckIdentity(proposal);
        Assert.Equal("Completed", proposal.GetProperty("contractStatus").GetString());
        Assert.Equal(4_000_000m, proposal.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(4_000_000m, proposal.GetProperty("tenantAmount").GetDecimal());
        Assert.Equal("fixture/key-02", proposal.GetProperty("evidenceReference").GetString());

        var parties = new[] { (ownerPath, owner), (tenantPath, tenant) };
        await CheckReviewsAsync(confirmed: false);
        foreach (var (path, token) in parties)
        {
            var confirmation = await SuccessAsync($"{path}/{proposalId}/confirmations", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 2 });
            CheckIdentity(confirmation);
            Assert.True(confirmation.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(path == tenantPath, confirmation.GetProperty("tenantConfirmed").GetBoolean());
        }
        await CheckReviewsAsync(confirmed: true);
        return proposalId;

        async Task CheckReviewsAsync(bool confirmed)
        {
            foreach (var (path, token) in parties)
            {
                var latest = await SuccessAsync(path, token);
                CheckIdentity(latest);
                Assert.Equal("Completed", latest.GetProperty("contractStatus").GetString());
                var review = await SuccessAsync($"{path}/{proposalId}/review", token);
                CheckIdentity(review);
                Assert.Equal(confirmed, review.GetProperty("landlordConfirmed").GetBoolean());
                Assert.Equal(confirmed, review.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(review.GetProperty("landlordObjected").GetBoolean());
                Assert.False(review.GetProperty("tenantObjected").GetBoolean());
                Assert.Equal(confirmed ? "Confirmed" : "AwaitingConfirmations", review.GetProperty("responseStatus").GetString());
                Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
                Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
                Assert.False(review.TryGetProperty("inFlight", out _));
                var amounts = review.GetProperty("amounts");
                Assert.Equal(3_000_000m, amounts.GetProperty("landlordReceived").GetDecimal());
                Assert.Equal(0m, amounts.GetProperty("tenantReceived").GetDecimal());
                Assert.Equal(1_000_000m, amounts.GetProperty("landlordRemaining").GetDecimal());
                Assert.Equal(4_000_000m, amounts.GetProperty("tenantRemaining").GetDecimal());
            }
        }

        void CheckIdentity(JsonElement result)
        {
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(2, result.GetProperty("revision").GetInt32());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await ReceiptRequestAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
