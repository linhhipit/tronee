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
    private static async Task CheckDualLedgerAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid attemptId, bool settled)
    {
        var id = sample.Key.DepositId;
        var owner = sample.Owner.Id;
        var tenant = sample.Tenant.Id;
        await fixture.QueryAsync(async db =>
        {
            var attempts = await db.Database.SqlQuery<AuditAttempt>($"""
                SELECT "AttemptId", "Revision", "RecipientId", "Amount", "Status", "Fee", receipt."ReceiptId"
                FROM "SamplePayoutAttempts"
                LEFT JOIN "SampleReceipts" AS receipt USING ("DepositId", "Revision", "ProposalId",
                    "PartId", "AttemptId", "ReceiptId", "RecipientId", "Amount")
                WHERE "DepositId" = {id} ORDER BY "AttemptOrder"
                """).ToListAsync();
            var expected = new List<(int Revision, Guid Recipient, decimal Amount, string Status, decimal? Fee)>
            {
                (1, owner, 3_000_000m, "Succeeded", 0m),
                (1, tenant, 5_000_000m, "Failed", 300m)
            };
            if (settled)
            {
                expected.Add((2, owner, 1_000_000m, "Succeeded", 0m));
                expected.Add((2, tenant, 4_000_000m, "Succeeded", 400m));
            }
            Assert.Equal(expected, attempts.Select(a => (a.Revision, a.RecipientId, a.Amount, a.Status, a.Fee)));
            Assert.Equal(attemptId, attempts[^1].AttemptId);

            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = {(settled ? 3 : 1)}
                    AND sum("Amount") = {(settled ? 8_000_000m : 3_000_000m)} AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());

            var events = await db.Database.SqlQuery<AuditEvent>($"""
                SELECT "AttemptId", "Status", "Fee", "ReceiptId", "OccurredAt", "EventOrder"
                FROM "SamplePayoutAudit" WHERE "DepositId" = {id} ORDER BY "EventOrder"
                """).ToListAsync();
            var history = new List<(Guid AttemptId, string Status, decimal? Fee, Guid? ReceiptId)>();
            foreach (var attempt in attempts)
            {
                Assert.Equal(attempt.Status == "Succeeded", attempt.ReceiptId.HasValue);
                history.Add((attempt.AttemptId, "Pending", null, null));
                if (attempt.RecipientId == tenant)
                    history.Add((attempt.AttemptId, "Unknown", null, null));
                history.Add((attempt.AttemptId, attempt.Status, attempt.Fee, attempt.ReceiptId));
            }
            Assert.Equal(history, events.Select(e => (e.AttemptId, e.Status, e.Fee, e.ReceiptId)));
            for (var i = 1; i < events.Count; i++)
            {
                Assert.True(events[i].EventOrder > events[i - 1].EventOrder);
                Assert.True(events[i].OccurredAt >= events[i - 1].OccurredAt);
            }

            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.Equal(settled ? RentalDepositStatus.Settled : RentalDepositStatus.Held, deposit.Status);
            var settledAt = await db.Database.SqlQuery<DateTimeOffset?>($"""
                SELECT "SettledAt" AS "Value" FROM "SampleSettlements"
                JOIN "SamplePayoutAttempts" USING ("DepositId", "ProposalId", "Revision", "AttemptId")
                WHERE "DepositId" = {id} AND "AttemptId" = {attemptId}
                """).SingleAsync();
            Assert.Equal<DateTimeOffset?>(settled ? deposit.UpdatedAt : null, settledAt);

            var notices = await db.Set<NotificationRow>().AsNoTracking()
                .Where(row => row.Type == NotificationKind.DepositSettled && row.TargetId == id).ToListAsync();
            Assert.Equal(settled ? 2 : 0, notices.Count);
            if (settled)
            {
                Assert.Single(notices, row => row.RecipientUserId == owner && row.Workspace == NotificationWorkspace.Landlord);
                Assert.Single(notices, row => row.RecipientUserId == tenant && row.Workspace == NotificationWorkspace.Tenant);
            }
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row => row.Direction == TransferDirection.Outgoing));
            return true;
        });
    }
}
