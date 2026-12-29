using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private sealed record AuditAttempt(Guid AttemptId, int Revision, Guid RecipientId, decimal Amount,
        string Status, decimal? Fee, Guid? ReceiptId);

    private sealed record AuditEvent(Guid AttemptId, string Status, decimal? Fee, Guid? ReceiptId,
        DateTimeOffset OccurredAt, long EventOrder);

    private static async Task CheckPayoutAuditAsync(RentalPostgresFixture fixture, ObservedCheckout sample, int revision)
    {
        var id = sample.Key.DepositId;
        await fixture.QueryAsync(async db =>
        {
            var attempts = await db.Database.SqlQuery<AuditAttempt>($"""
                SELECT "AttemptId", "Revision", "RecipientId", "Amount", "Status", "Fee", "ReceiptId"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id} ORDER BY "AttemptOrder"
                """).ToListAsync();
            var events = await db.Database.SqlQuery<AuditEvent>($"""
                SELECT "AttemptId", "Status", "Fee", "ReceiptId", "OccurredAt", "EventOrder"
                FROM "SamplePayoutAudit" WHERE "DepositId" = {id} ORDER BY "EventOrder"
                """).ToListAsync();

            Assert.InRange(revision, 8, 9);
            int[] revisions = revision == 8 ? [6, 8, 8, 8, 8] : [6, 8, 8, 8, 8, 8, 9, 9];
            Assert.Equal(revisions, attempts.Select(a => a.Revision));
            var unknown = Assert.Single(attempts, a => a.Revision == 8 &&
                a.RecipientId == sample.Owner.Id && a.Amount == 250_000m);

            var expected = new List<(Guid AttemptId, string Status, decimal? Fee, Guid? ReceiptId)>();
            foreach (var attempt in attempts)
            {
                Assert.True(attempt.Status is "Succeeded" or "Failed");
                expected.Add((attempt.AttemptId, "Pending", null, null));
                if (attempt.AttemptId == unknown.AttemptId)
                    expected.Add((attempt.AttemptId, "Unknown", null, null));
                expected.Add((attempt.AttemptId, attempt.Status, attempt.Fee, attempt.ReceiptId));
            }

            Assert.Equal(expected, events.Select(e => (e.AttemptId, e.Status, e.Fee, e.ReceiptId)));
            for (var i = 1; i < events.Count; i++)
            {
                Assert.True(events[i].EventOrder > events[i - 1].EventOrder);
                Assert.True(events[i].OccurredAt >= events[i - 1].OccurredAt);
            }
            return true;
        });
    }
}
