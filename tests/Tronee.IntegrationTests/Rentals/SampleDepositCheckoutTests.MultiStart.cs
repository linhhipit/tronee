using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<Guid> StartMultiAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var change = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 7,
            landlordAmount = 3_000_000m,
            evidenceReference = "fixture/key-08"
        };
        var proposal = await SuccessAsync(ownerPath, owner, change);
        var proposalId = proposal.GetProperty("proposalId").GetGuid();
        Assert.NotEqual(Guid.Empty, proposalId);
        Assert.Equal(id, proposal.GetProperty("contractId").GetGuid());
        Assert.Equal(8, proposal.GetProperty("revision").GetInt32());
        Assert.Equal(change.landlordAmount, proposal.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(5_000_000m, proposal.GetProperty("tenantAmount").GetDecimal());
        Assert.True(proposal.GetProperty("sampleOnly").GetBoolean());

        var parties = new[] { (ownerPath, owner), (tenantPath, tenant) };
        foreach (var (path, token) in parties)
        {
            var confirmation = await SuccessAsync($"{path}/{proposalId}/confirmations", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 8 });
            Assert.Equal(proposalId, confirmation.GetProperty("proposalId").GetGuid());
            Assert.Equal(8, confirmation.GetProperty("revision").GetInt32());
            Assert.True(confirmation.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(path == tenantPath, confirmation.GetProperty("tenantConfirmed").GetBoolean());
        }

        Assert.True(JsonElement.DeepEquals(proposal, await SuccessAsync(ownerPath, owner, change)));
        Assert.Equal(8, await fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
            SELECT max("Revision") AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id}
            """).SingleAsync()));
        foreach (var (path, token) in parties)
        {
            var review = await SuccessAsync($"{path}/{proposalId}/review", token);
            Assert.Equal(proposalId, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(8, review.GetProperty("revision").GetInt32());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.False(review.TryGetProperty("inFlight", out _));
            var amounts = review.GetProperty("amounts");
            Assert.Equal(500_000m, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(1_000_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(2_500_000m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(4_000_000m, amounts.GetProperty("tenantRemaining").GetDecimal());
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
