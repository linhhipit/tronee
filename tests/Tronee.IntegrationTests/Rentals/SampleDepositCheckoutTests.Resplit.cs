using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<Guid> StartResplitAsync(ObservedCheckout sample, HttpClient client,
        string owner, string tenant, Guid proposal)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var unchanged = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 8,
            landlordAmount = 3_000_000m,
            evidenceReference = "fixture/key-08"
        };
        var current = await SuccessAsync(ownerPath, owner, unchanged);
        Assert.Equal(proposal, current.GetProperty("proposalId").GetGuid());
        Assert.Equal(8, current.GetProperty("revision").GetInt32());
        Assert.Equal("Completed", current.GetProperty("contractStatus").GetString());
        var disputed = await SuccessAsync($"{tenantPath}/{proposal}/review", tenant);
        Assert.Equal(proposal, disputed.GetProperty("proposalId").GetGuid());
        Assert.Equal(8, disputed.GetProperty("revision").GetInt32());
        Assert.Equal("Disputed", disputed.GetProperty("responseStatus").GetString());
        Assert.True(disputed.GetProperty("tenantObjected").GetBoolean());
        Assert.False(disputed.TryGetProperty("inFlight", out _));

        var next = await SuccessAsync(ownerPath, owner, unchanged with
        {
            requestId = Guid.NewGuid(),
            landlordAmount = 4_000_000m,
            evidenceReference = "fixture/key-09"
        });
        var proposalId = next.GetProperty("proposalId").GetGuid();
        Assert.NotEqual(Guid.Empty, proposalId);
        Assert.NotEqual(proposal, proposalId);
        Assert.Equal(id, next.GetProperty("contractId").GetGuid());
        Assert.Equal(9, next.GetProperty("revision").GetInt32());
        Assert.Equal(4_000_000m, next.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(4_000_000m, next.GetProperty("tenantAmount").GetDecimal());
        Assert.Equal("Completed", next.GetProperty("contractStatus").GetString());
        Assert.True(next.GetProperty("sampleOnly").GetBoolean());

        var parties = new[] { (ownerPath, owner), (tenantPath, tenant) };
        foreach (var (path, token) in parties)
        {
            var confirmation = await SuccessAsync($"{path}/{proposalId}/confirmations", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 9 });
            Assert.Equal(proposalId, confirmation.GetProperty("proposalId").GetGuid());
            Assert.Equal(9, confirmation.GetProperty("revision").GetInt32());
            Assert.True(confirmation.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(path == tenantPath, confirmation.GetProperty("tenantConfirmed").GetBoolean());
        }

        foreach (var (path, token) in parties)
        {
            var latest = await SuccessAsync(path, token);
            Assert.Equal(proposalId, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal("Completed", latest.GetProperty("contractStatus").GetString());
            var review = await SuccessAsync($"{path}/{proposalId}/review", token);
            Assert.Equal(proposalId, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(9, review.GetProperty("revision").GetInt32());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.False(review.TryGetProperty("inFlight", out _));
            var amounts = review.GetProperty("amounts");
            Assert.Equal(3_000_000m, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(1_500_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(1_000_000m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(2_500_000m, amounts.GetProperty("tenantRemaining").GetDecimal());
        }
        return proposalId;

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await ReceiptRequestAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
