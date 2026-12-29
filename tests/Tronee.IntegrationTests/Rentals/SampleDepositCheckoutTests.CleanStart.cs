using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<Guid> StartCleanPayoutAsync(ObservedCheckout sample, HttpClient client,
        string owner, string tenant, decimal landlordAmount)
    {
        Assert.Equal(8_000_000m, sample.Confirmed.Amount);
        Assert.True(landlordAmount is 0m or 3_000_000m or 8_000_000m);
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var change = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 0,
            landlordAmount,
            evidenceReference = landlordAmount == 0m ? null : "fixture/key-01"
        };
        var proposal = await SuccessAsync(ownerPath, owner, change);
        var proposalId = proposal.GetProperty("proposalId").GetGuid();
        Assert.NotEqual(Guid.Empty, proposalId);
        CheckIdentity(proposal);
        Assert.Equal(landlordAmount, proposal.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(8_000_000m - landlordAmount, proposal.GetProperty("tenantAmount").GetDecimal());
        Assert.Equal(change.evidenceReference, proposal.GetProperty("evidenceReference").GetString());
        Assert.Equal("AwaitingSettlement", proposal.GetProperty("contractStatus").GetString());
        Assert.True(JsonElement.DeepEquals(proposal, await SuccessAsync(ownerPath, owner, change)));

        var parties = new[] { (tenantPath, tenant), (ownerPath, owner) };
        foreach (var (path, token) in parties)
        {
            var confirmation = await SuccessAsync($"{path}/{proposalId}/confirmations", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 1 });
            CheckIdentity(confirmation);
            Assert.True(confirmation.GetProperty("tenantConfirmed").GetBoolean());
            Assert.Equal(path == ownerPath, confirmation.GetProperty("landlordConfirmed").GetBoolean());
        }

        foreach (var (path, token) in parties)
        {
            var review = await SuccessAsync($"{path}/{proposalId}/review", token);
            CheckIdentity(review);
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("NotStarted", review.GetProperty("payoutStatus").GetString());
            Assert.False(review.TryGetProperty("amounts", out _));
            Assert.False(review.TryGetProperty("inFlight", out _));
        }
        return proposalId;

        void CheckIdentity(JsonElement result)
        {
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(1, result.GetProperty("revision").GetInt32());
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
