using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReceiptDisputeAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals/{proposal}";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals/{proposal}";
        var confirmationId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "RequestId" AS "Value" FROM "SampleConfirmationRequests"
            WHERE "ContractId" = {id} AND "Revision" = 4 AND "Side" = 'Tenant'
            """).SingleAsync());

        var objection = new { requestId = Guid.NewGuid(), expectedRevision = 4, reason = "Kiểm tra phần cọc còn lại" };
        var first = await SuccessAsync($"{tenantPath}/objections", tenant, objection);
        Assert.Equal(id, first.GetProperty("contractId").GetGuid());
        Assert.Equal(proposal, first.GetProperty("proposalId").GetGuid());
        Assert.Equal(4, first.GetProperty("revision").GetInt32());
        Assert.False(first.GetProperty("landlordObjected").GetBoolean());
        Assert.True(first.GetProperty("tenantObjected").GetBoolean());
        Assert.True(first.GetProperty("sampleOnly").GetBoolean());
        var replay = await SuccessAsync($"{tenantPath}/objections", tenant, objection);
        Assert.True(JsonElement.DeepEquals(first, replay));

        var confirmation = new { requestId = confirmationId, expectedRevision = 4 };
        await ProblemAsync(await ReceiptRequestAsync(client, $"{tenantPath}/confirmations", tenant, confirmation),
            409, "contract_confirmation_unavailable");

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            var review = await SuccessAsync($"{path}/review", token);
            Assert.Equal(12, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(4, review.GetProperty("revision").GetInt32());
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
            Assert.Equal(1_000_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(1_500_000m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(sample.Confirmed.Amount - 2_000_000m - 1_000_000m,
                amounts.GetProperty("tenantRemaining").GetDecimal());
        }

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await ReceiptRequestAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
