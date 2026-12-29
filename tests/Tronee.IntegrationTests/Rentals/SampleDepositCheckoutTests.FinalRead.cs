using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFinalReadAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, bool settled)
    {
        var id = sample.Key.DepositId;
        foreach (var (path, token) in new[] { ($"/api/landlord/contracts/{id}", owner), ($"/api/contracts/{id}", tenant) })
        {
            using var contractResponse = await ReceiptRequestAsync(client, path, token);
            Assert.Equal(HttpStatusCode.OK, contractResponse.StatusCode);
            var details = await contractResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(id, details.GetProperty("id").GetGuid());
            Assert.Equal("Completed", details.GetProperty("status").GetString());

            var proposalPath = $"{path}/sample-deposit-proposals";
            using var proposalResponse = await ReceiptRequestAsync(client, proposalPath, token);
            Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);
            var latest = await proposalResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal(8, latest.GetProperty("revision").GetInt32());
            Assert.Equal("Completed", latest.GetProperty("contractStatus").GetString());

            var reviewPath = $"{proposalPath}/{proposal}/review";
            using var response = await ReceiptRequestAsync(client, reviewPath, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(settled ? 12 : 13, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(8, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal(settled ? "Paid" : "PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            var amounts = review.GetProperty("amounts");
            Assert.Equal(4, amounts.EnumerateObject().Count());
            Assert.Equal(3_000_000m, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(0m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(settled ? 5_000_000m : 1_500_000m, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(settled ? 0m : 3_500_000m, amounts.GetProperty("tenantRemaining").GetDecimal());

            if (settled)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal("Tenant", attempt.GetProperty("side").GetString());
            Assert.Equal(3_500_000m, attempt.GetProperty("amount").GetDecimal());
            Assert.Equal("Pending", attempt.GetProperty("status").GetString());
        }

        await fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.Equal(settled ? RentalDepositStatus.Settled : RentalDepositStatus.Held, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return true;
        });
    }
}
