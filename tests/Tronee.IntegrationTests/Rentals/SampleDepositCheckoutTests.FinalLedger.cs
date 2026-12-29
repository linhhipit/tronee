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
    private static async Task CheckFinalLedgerAsync(RentalPostgresFixture fixture, ObservedCheckout sample, Guid proposal)
    {
        var id = sample.Key.DepositId;
        await fixture.QueryAsync(async db =>
        {
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 5 AND sum("Fee") = 1000
                    AND count(*) FILTER (WHERE "Revision" = 6 AND "Status" = 'Failed'
                        AND "RecipientId" = {sample.Owner.Id} AND "Amount" = 250000
                        AND "Fee" = 300 AND "ReceiptId" IS NULL) = 1 AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                """).SingleAsync());

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 4
                    AND count(*) FILTER (WHERE "RecipientId" = {sample.Owner.Id}
                        AND "Amount" = 250000 AND "Fee" = 100) = 1
                    AND count(*) FILTER (WHERE "RecipientId" = {sample.Tenant.Id}
                        AND "Amount" = 500000 AND "Fee" = 200) = 1
                    AND count(*) FILTER (WHERE "RecipientId" = {sample.Owner.Id}
                        AND "Amount" = 2250000 AND "Fee" = 0) = 1
                    AND count(*) FILTER (WHERE "RecipientId" = {sample.Tenant.Id}
                        AND "Amount" = 3500000 AND "Fee" = 400) = 1 AS "Value"
                FROM "SamplePayoutAttempts"
                JOIN "SampleReceipts" USING ("DepositId", "Revision", "ProposalId", "PartId",
                    "AttemptId", "ReceiptId", "RecipientId", "Amount")
                WHERE "DepositId" = {id} AND "Revision" = 8 AND "ProposalId" = {proposal}
                    AND "Status" = 'Succeeded'
                """).SingleAsync());

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 7 AND sum("Amount") = 8000000
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Owner.Id}) = 3000000
                    AND sum("Amount") FILTER (WHERE "RecipientId" = {sample.Tenant.Id}) = 5000000 AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());

            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.Equal(RentalDepositStatus.Settled, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return true;
        });
    }
}
