using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckResplitReadAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, bool settled)
    {
        var id = sample.Key.DepositId;
        var tenantReceived = settled ? 4_000_000m : 1_500_000m;
        foreach (var (path, token) in new[] { ($"/api/landlord/contracts/{id}", owner), ($"/api/contracts/{id}", tenant) })
        {
            var proposalPath = $"{path}/sample-deposit-proposals";
            using var proposalResponse = await ReceiptRequestAsync(client, proposalPath, token);
            Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);
            var latest = await proposalResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(9, latest.EnumerateObject().Count());
            Assert.Equal(id, latest.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, latest.GetProperty("proposalId").GetGuid());
            Assert.Equal(9, latest.GetProperty("revision").GetInt32());
            Assert.Equal("Completed", latest.GetProperty("contractStatus").GetString());
            Assert.Equal(4_000_000m, latest.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(4_000_000m, latest.GetProperty("tenantAmount").GetDecimal());
            Assert.True(latest.GetProperty("sampleOnly").GetBoolean());

            var reviewPath = $"{proposalPath}/{proposal}/review";
            using var response = await ReceiptRequestAsync(client, reviewPath, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(12, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(9, review.GetProperty("revision").GetInt32());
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
            Assert.Equal(4_000_000m, amounts.GetProperty("landlordReceived").GetDecimal());
            Assert.Equal(0m, amounts.GetProperty("landlordRemaining").GetDecimal());
            Assert.Equal(tenantReceived, amounts.GetProperty("tenantReceived").GetDecimal());
            Assert.Equal(4_000_000m - tenantReceived, amounts.GetProperty("tenantRemaining").GetDecimal());

            Assert.False(review.TryGetProperty("inFlight", out _));
        }

        await fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.Equal(settled ? RentalDepositStatus.Settled : RentalDepositStatus.Held, deposit.Status);
            Assert.Equal(settled ? 2 : 0, await db.Set<NotificationRow>().CountAsync(row =>
                row.Type == NotificationKind.DepositSettled && row.TargetId == id));
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = {(settled ? 8 : 7)}
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Owner.Id}) = 4000000
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Tenant.Id}) = {tenantReceived} AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 2 AND count(*) FILTER (WHERE "RecipientId" = {sample.Tenant.Id}
                    AND "Amount" = 3500000 AND "ReceiptId" IS NULL) = 2 AS "Value"
                FROM "SamplePayoutAttempts"
                WHERE "DepositId" = {id} AND "Revision" = 8 AND "Status" = 'Failed'
                """).SingleAsync());
            return true;
        });
    }
}
