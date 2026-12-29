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
    private static async Task CheckMultiReadAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, decimal landlordReceived, decimal tenantReceived,
        string? pendingSide, decimal pendingAmount, string pendingStatus = "Pending")
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            using var response = await ReceiptRequestAsync(client, $"{path}/{proposal}/review", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(pendingSide is null ? 12 : 13, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(8, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("PartiallyPaid", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());

            var amounts = review.GetProperty("amounts");
            Assert.Equal(4, amounts.EnumerateObject().Count());
            Assert.Equal(landlordReceived, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(3_000_000m - landlordReceived, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(tenantReceived, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(5_000_000m - tenantReceived, amounts.GetProperty("tenantRemaining").GetDecimal());

            if (pendingSide is null)
            {
                Assert.False(review.TryGetProperty("inFlight", out _));
                continue;
            }

            var attempt = review.GetProperty("inFlight");
            Assert.Equal(3, attempt.EnumerateObject().Count());
            Assert.Equal(pendingSide, attempt.GetProperty("side").GetString());
            Assert.Equal(pendingAmount, attempt.GetProperty("amount").GetDecimal());
            Assert.Equal(pendingStatus, attempt.GetProperty("status").GetString());
        }

        await fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            if (pendingStatus == "Unknown")
            {
                var recipient = pendingSide == "Landlord" ? sample.Owner.Id : sample.Tenant.Id;
                Assert.True(await db.Database.SqlQuery<bool>($"""
                    SELECT count(*) = 1 AND count(*) FILTER (WHERE "Status" = 'Unknown'
                        AND "Revision" = 8 AND "ProposalId" = {proposal}
                        AND "RecipientId" = {recipient} AND "Amount" = {pendingAmount}
                        AND "Fee" IS NULL AND "ReceiptId" IS NULL) = 1 AS "Value"
                    FROM "SamplePayoutAttempts"
                    WHERE "DepositId" = {id} AND "Status" IN ('Pending', 'Unknown')
                    """).SingleAsync());
            }
            return true;
        });
    }
}
