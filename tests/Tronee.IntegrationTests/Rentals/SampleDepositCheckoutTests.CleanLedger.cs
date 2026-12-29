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
    private static async Task CheckCleanLedgerAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid proposal, decimal landlordAmount)
    {
        var id = sample.Key.DepositId;
        var tenantAmount = 8_000_000m - landlordAmount;
        var parts = (landlordAmount > 0 ? 1 : 0) + (tenantAmount > 0 ? 1 : 0);
        await fixture.QueryAsync(async db =>
        {
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = {parts} AND count(*) FILTER (WHERE "ProposalId" = {proposal}) = {parts}
                    AND sum("Amount") = 8000000
                    AND coalesce(sum("Amount") FILTER (WHERE "RecipientId" = {sample.Owner.Id}), 0) = {landlordAmount}
                    AND coalesce(sum("Amount") FILTER (WHERE "RecipientId" = {sample.Tenant.Id}), 0) = {tenantAmount}
                    AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());

            var attempts = await db.Database.SqlQuery<AuditAttempt>($"""
                SELECT "AttemptId", "Revision", "RecipientId", "Amount", "Status", "Fee", receipt."ReceiptId"
                FROM "SamplePayoutAttempts"
                LEFT JOIN "SampleReceipts" AS receipt USING ("DepositId", "Revision", "ProposalId",
                    "PartId", "AttemptId", "ReceiptId", "RecipientId", "Amount")
                WHERE "DepositId" = {id}
                """).ToListAsync();
            Assert.Equal(parts, attempts.Count);

            var events = await db.Database.SqlQuery<AuditEvent>($"""
                SELECT "AttemptId", "Status", "Fee", "ReceiptId", "OccurredAt", "EventOrder"
                FROM "SamplePayoutAudit" WHERE "DepositId" = {id} ORDER BY "EventOrder"
                """).ToListAsync();
            Assert.Equal(2 * parts, events.Count);
            for (var i = 1; i < events.Count; i++)
            {
                Assert.True(events[i].EventOrder > events[i - 1].EventOrder);
                Assert.True(events[i].OccurredAt >= events[i - 1].OccurredAt);
            }
            foreach (var attempt in attempts)
            {
                Assert.NotNull(attempt.ReceiptId);
                Assert.Equal(1, attempt.Revision);
                Assert.True(attempt.Amount > 0);
                Assert.Equal("Succeeded", attempt.Status);
                Assert.Equal(0m, attempt.Fee);
                Assert.Collection(events.Where(e => e.AttemptId == attempt.AttemptId),
                    pending =>
                    {
                        Assert.Equal("Pending", pending.Status);
                        Assert.Null(pending.Fee);
                        Assert.Null(pending.ReceiptId);
                    },
                    succeeded =>
                    {
                        Assert.Equal("Succeeded", succeeded.Status);
                        Assert.Equal(0m, succeeded.Fee);
                        Assert.Equal(attempt.ReceiptId, succeeded.ReceiptId);
                    });
            }

            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Settled, deposit.Status);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row => row.Direction == TransferDirection.Outgoing));
            return true;
        });
    }
}
