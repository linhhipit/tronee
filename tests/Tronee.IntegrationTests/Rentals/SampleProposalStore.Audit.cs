using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    internal const string AuditSchema = """
        CREATE TABLE "SamplePayoutAudit" (
            "EventOrder" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "DepositId" uuid NOT NULL,
            "AttemptId" uuid NOT NULL REFERENCES "SamplePayoutAttempts" ("AttemptId"),
            "OccurredAt" timestamptz NOT NULL,
            "Status" text NOT NULL CHECK ("Status" IN ('Pending','Unknown','Failed','Succeeded')),
            "Fee" numeric(14,2),
            "ReceiptId" uuid REFERENCES "SampleReceipts" ("ReceiptId"),
            UNIQUE ("AttemptId", "Status"),
            CHECK (("Status" IN ('Failed','Succeeded')) = ("Fee" IS NOT NULL)),
            CHECK (("Status" = 'Succeeded') = ("ReceiptId" IS NOT NULL))
        )
        """;

    // Copy only the persisted transition, inside the same locked transaction.
    private async Task AuditAsync(Guid attemptId, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SamplePayoutAudit" ("DepositId", "AttemptId", "OccurredAt", "Status", "Fee", "ReceiptId")
            SELECT "DepositId", "AttemptId", {now}, "Status", "Fee", "ReceiptId"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {key.DepositId} AND "AttemptId" = {attemptId}
                AND "ApprovedAt" <= {now} AND NOT EXISTS (
                    SELECT 1 FROM "SamplePayoutAudit" WHERE "DepositId" = {key.DepositId} AND "OccurredAt" > {now})
            """, token);
        if (count != 1)
            throw new InvalidOperationException("Missing or out-of-order sample payout transition.");
    }
}
