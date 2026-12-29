using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

// An independent test decision for one exact share, not the two proposal confirmations.
internal sealed record SampleShare(Guid DepositId, Guid ProposalId, int Revision, ApprovedPayout Part,
    ApprovedPayout OwnerConsent, ApprovedPayout TenantConsent, Guid ApproverId, DateTimeOffset ApprovedAt, bool Final = false);

internal sealed record SampleLookup(PayoutObservation Observation, Guid? ReceiptId);

internal sealed partial class SampleProposalStore
{
    internal const string AttemptSchema = """
        CREATE TABLE "SamplePayoutAttempts" (
            "AttemptId" uuid PRIMARY KEY,
            "AttemptOrder" bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
            "DepositId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "ProposalId" uuid NOT NULL,
            "PartId" uuid NOT NULL,
            "RecipientId" uuid NOT NULL,
            "Amount" numeric(14,2) NOT NULL CHECK ("Amount" BETWEEN 0.01 AND 999999999999.99),
            "ApproverId" uuid NOT NULL,
            "ApprovedAt" timestamptz NOT NULL,
            "Status" text NOT NULL CHECK ("Status" IN ('Pending','Unknown','Failed','Succeeded')),
            "Fee" numeric(14,2) CHECK ("Fee" BETWEEN 0 AND 999999999999.99),
            "ReceiptId" uuid UNIQUE REFERENCES "SampleReceipts" ("ReceiptId"),
            CHECK (("Status" IN ('Failed','Succeeded')) = ("Fee" IS NOT NULL)),
            CHECK (("Status" = 'Succeeded') = ("ReceiptId" IS NOT NULL)),
            FOREIGN KEY ("DepositId", "Revision", "ProposalId")
                REFERENCES "SampleProposals" ("ContractId", "Revision", "ProposalId")
        );
        CREATE UNIQUE INDEX "OneLiveShare" ON "SamplePayoutAttempts" ("PartId") WHERE "Status" <> 'Failed';
        CREATE UNIQUE INDEX "OneOpenAttempt" ON "SamplePayoutAttempts" ("DepositId") WHERE "Status" IN ('Pending','Unknown');
        """;

    private sealed record AttemptRow(Guid AttemptId, Guid ProposalId, int Revision, Guid PartId, Guid RecipientId,
        decimal Amount, Guid ApproverId, DateTimeOffset ApprovedAt, string Status, decimal? Fee, Guid? ReceiptId);

    private sealed record Ledger(DepositReceiptBalance Balance, ImmutableArray<VerifiedPayout> Receipts,
        List<AttemptRow> Rows, SampleInFlight? InFlight, IReadOnlyDictionary<Guid, SampleShare> Shares);

    private async Task<List<AttemptRow>> AttemptsAsync(Guid id, CancellationToken token) =>
        await db.Database.SqlQuery<AttemptRow>($"""
            SELECT "AttemptId", "ProposalId", "Revision", "PartId", "RecipientId", "Amount", "ApproverId",
                   "ApprovedAt", "Status", "Fee", "ReceiptId"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
            ORDER BY "AttemptOrder" FOR UPDATE
            """).ToListAsync(token);

    private bool ValidShare(SampleShare share) =>
        share.DepositId == key.DepositId && share.ApproverId != Guid.Empty &&
        share.ApprovedAt.Offset == TimeSpan.Zero && share.ApprovedAt.Ticks % TimeSpan.TicksPerMicrosecond == 0 &&
        share.ApprovedAt <= clock.GetUtcNow() && share.OwnerConsent == share.Part && share.TenantConsent == share.Part &&
        !payouts.Succeeded.Any(x => x.PartId == share.Part.PartId) &&
        DepositPayoutReconciliation.Open(share.DepositId, share.ProposalId, share.Part.Amount, [share.Part], false) is not null;

    // Terminal outcomes must still match the independently supplied lookup after a host restart.
    private bool MatchesAttempt(AttemptRow row, SampleShare share)
    {
        if (row.ProposalId != share.ProposalId || row.Revision != share.Revision ||
            row.ApproverId != share.ApproverId || row.ApprovedAt != share.ApprovedAt ||
            share.Part != new ApprovedPayout(row.PartId, row.RecipientId, row.Amount) ||
            row.AttemptId == Guid.Empty || payouts.Succeeded.Any(x => x.AttemptId == row.AttemptId))
            return false;

        if (row.Status is "Pending" or "Unknown")
            return row.Fee is null;

        var attempt = new PayoutAttempt(key.DepositId, row.ProposalId, share.Part, row.AttemptId);
        var expected = new PayoutObservation(attempt, Enum.Parse<PayoutStatus>(row.Status), row.Fee);
        return payouts.Reports.TryGetValue(row.AttemptId, out var lookup) &&
            lookup == new SampleLookup(expected, row.ReceiptId);
    }

    private static bool Fits(SampleShare share, RentalContract contract, SampleProposalView proposal,
        DepositReceiptBalance balance)
    {
        var remaining = share.Part.RecipientId == contract.Source.LandlordUserId
            ? proposal.LandlordAmount - balance.LandlordReceived
            : share.Part.RecipientId == contract.PrimaryTenantUserId
                ? proposal.TenantAmount - balance.TenantReceived : 0;
        return proposal.ProposalId == share.ProposalId && proposal.Revision == share.Revision &&
            share.ApprovedAt >= proposal.CreatedAt && share.Part.Amount <= remaining &&
            share.Part.Amount <= balance.Total - balance.LandlordReceived - balance.TenantReceived;
    }
}
