using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckMultiLedgerAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid proposal, Guid landlordAttempt, Guid tenantAttempt)
    {
        var id = sample.Key.DepositId;
        await fixture.QueryAsync(async db =>
        {
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 3 AND sum("Fee") = 600
                    AND count(*) FILTER (WHERE "Revision" = 6 AND "Status" = 'Failed'
                        AND "RecipientId" = {sample.Owner.Id} AND "Amount" = 250000
                        AND "Fee" = 300 AND "ReceiptId" IS NULL) = 1 AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                """).SingleAsync());

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) FILTER (WHERE "AttemptId" = {landlordAttempt}
                        AND "RecipientId" = {sample.Owner.Id} AND "Amount" = 250000 AND "Fee" = 100) = 1
                    AND count(*) FILTER (WHERE "AttemptId" = {tenantAttempt}
                        AND "RecipientId" = {sample.Tenant.Id} AND "Amount" = 500000 AND "Fee" = 200) = 1 AS "Value"
                FROM "SamplePayoutAttempts"
                JOIN "SampleReceipts" USING ("DepositId", "Revision", "ProposalId", "PartId",
                    "AttemptId", "ReceiptId", "RecipientId", "Amount")
                WHERE "DepositId" = {id} AND "Revision" = 8 AND "ProposalId" = {proposal}
                    AND "Status" = 'Succeeded'
                """).SingleAsync());

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 5
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Owner.Id}) = 750000
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Tenant.Id}) = 1500000 AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());

            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return true;
        });
    }
}
