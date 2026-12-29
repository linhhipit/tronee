using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

// Supplied by the test host, independently of the persisted receipt rows and HTTP requests.
internal sealed record SamplePayoutHistory(ImmutableArray<VerifiedPayout> Succeeded, SampleShare? Share = null)
{
    public ImmutableArray<SampleShare> AdditionalShares { get; init; } = [];
    internal ImmutableDictionary<Guid, SampleLookup> Reports { get; init; } = ImmutableDictionary<Guid, SampleLookup>.Empty;
}

internal sealed partial class SampleProposalStore
{
    internal const string ReceiptSchema = """
        CREATE TABLE "SampleReceipts" (
            "DepositId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "ProposalId" uuid NOT NULL,
            "PartId" uuid NOT NULL UNIQUE,
            "AttemptId" uuid NOT NULL UNIQUE,
            "RecipientId" uuid NOT NULL,
            "Amount" numeric(14,2) NOT NULL CHECK ("Amount" > 0 AND "Amount" <= 999999999999.99),
            "ReceiptId" uuid PRIMARY KEY,
            FOREIGN KEY ("DepositId", "Revision", "ProposalId")
                REFERENCES "SampleProposals" ("ContractId", "Revision", "ProposalId")
        );
        """;

    // Called after locking the contract and matching the original deposit credit.
    private async Task<Ledger?> ReadBalanceAsync(RentalContract contract, decimal total, CancellationToken token)
    {
        if (payouts.Succeeded.IsDefault || payouts.AdditionalShares.IsDefault)
            return null;
        var id = contract.RentalRequestId;
        var shares = new Dictionary<Guid, SampleShare>();
        var approvals = payouts.Share is { } original ? payouts.AdditionalShares.Add(original) : payouts.AdditionalShares;
        foreach (var approval in approvals)
        {
            if (approval is null || !shares.TryAdd(approval.Part.PartId, approval))
                return null;
        }

        var rows = await AttemptsAsync(id, token);
        // A lookup must refer to the exact registered attempt, even if both shares have the same amount.
        var registered = rows.ToDictionary(row => row.AttemptId);
        foreach (var (attemptId, report) in payouts.Reports)
        {
            if (!registered.TryGetValue(attemptId, out var row) || !shares.TryGetValue(row.PartId, out var approval) ||
                report.Observation.Attempt != new PayoutAttempt(id, row.ProposalId, approval.Part, attemptId))
                return null;
        }
        var expected = payouts.Succeeded;
        SampleInFlight? pending = null;
        foreach (var row in rows)
        {
            if (!shares.TryGetValue(row.PartId, out var share) || !ValidShare(share) || !MatchesAttempt(row, share))
                return null;
            if (row.Status == "Succeeded")
                expected = expected.Add(new(id, row.ProposalId, row.PartId, row.AttemptId, row.RecipientId, row.Amount,
                    row.ReceiptId!.Value));
            if (row.Status is "Pending" or "Unknown")
                pending = new(row.RecipientId == contract.Source.LandlordUserId ? "Landlord" : "Tenant", row.Amount, row.Status);
        }
        var stored = await db.Database.SqlQuery<VerifiedPayout>($"""
            SELECT "DepositId", "ProposalId", "PartId", "AttemptId", "RecipientId", "Amount", "ReceiptId"
            FROM "SampleReceipts" WHERE "DepositId" = {id} ORDER BY "ReceiptId" FOR UPDATE
            """).ToListAsync(token);
        var balance = DepositReceiptBalance.Match(id, contract.Source.LandlordUserId, contract.PrimaryTenantUserId,
            total, expected, stored);
        // This host only models an open deposit. It has no settlement or closing operation.
        return balance is not null && balance.LandlordReceived + balance.TenantReceived < total
            ? new Ledger(balance, expected, rows, pending, shares) : null;
    }

    private async Task<bool> MatchesOriginsAsync(RentalContract contract, IReadOnlyList<SampleProposalView> versions,
        Ledger ledger, CancellationToken token)
    {
        var balance = ledger.Balance;
        if (ledger.Rows.SingleOrDefault(row => row.Status is "Pending" or "Unknown") is { } open &&
            (versions.LastOrDefault() is not { } latest || !Fits(ledger.Shares[open.PartId], contract, latest, balance)))
            return false;
        if (ledger.Receipts.IsEmpty && ledger.Rows.Count == 0)
            return true;

        // Validate cumulative allocations in revision order. A later proposal cannot erase an earlier receipt.
        var receipts = ledger.Receipts.Distinct().ToLookup(row => row.ProposalId);
        decimal landlord = 0, tenant = 0;
        foreach (var version in versions)
        {
            if (receipts.Contains(version.ProposalId) || ledger.Rows.Any(row => row.ProposalId == version.ProposalId))
            {
                var state = await ReadResponsesAsync(contract, version, null, token);
                if (state is null || state.Confirmed.Count != 2 || state.LastConfirmation is not { } confirmed ||
                    ledger.Rows.Any(row => row.ProposalId == version.ProposalId && row.ApprovedAt < confirmed))
                    return false;
                foreach (var receipt in receipts[version.ProposalId])
                {
                    if (receipt.RecipientId == contract.Source.LandlordUserId)
                        landlord += receipt.Amount;
                    else
                        tenant += receipt.Amount;
                }
            }
            if (version.LandlordAmount < landlord || version.TenantAmount < tenant)
                return false;
        }
        return landlord == balance.LandlordReceived && tenant == balance.TenantReceived;
    }
}
