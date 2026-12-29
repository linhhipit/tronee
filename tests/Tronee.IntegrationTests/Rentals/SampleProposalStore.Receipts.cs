using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

// Supplied by the test host, independently of the persisted receipt rows and HTTP requests.
internal sealed record SamplePayoutHistory(ImmutableArray<VerifiedPayout> Succeeded);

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
    private async Task<DepositReceiptBalance?> ReadBalanceAsync(RentalContract contract, decimal total, CancellationToken token)
    {
        if (payouts.Succeeded.IsDefault)
            return null;
        var id = contract.RentalRequestId;
        var stored = await db.Database.SqlQuery<VerifiedPayout>($"""
            SELECT "DepositId", "ProposalId", "PartId", "AttemptId", "RecipientId", "Amount", "ReceiptId"
            FROM "SampleReceipts" WHERE "DepositId" = {id} ORDER BY "ReceiptId" FOR UPDATE
            """).ToListAsync(token);
        var balance = DepositReceiptBalance.Match(id, contract.Source.LandlordUserId, contract.PrimaryTenantUserId,
            total, payouts.Succeeded, stored);
        // This host only models an open deposit. It has no settlement or closing operation.
        return balance is not null && balance.LandlordReceived + balance.TenantReceived < total ? balance : null;
    }

    private async Task<bool> MatchesOriginsAsync(RentalContract contract, IReadOnlyList<SampleProposalView> versions,
        DepositReceiptBalance balance, CancellationToken token)
    {
        if (payouts.Succeeded.IsEmpty)
            return true;

        // Validate cumulative allocations in revision order. A later proposal cannot erase an earlier receipt.
        var receipts = payouts.Succeeded.Distinct().ToLookup(row => row.ProposalId);
        decimal landlord = 0, tenant = 0;
        foreach (var version in versions)
        {
            if (receipts.Contains(version.ProposalId))
            {
                var state = await ReadResponsesAsync(contract, version, null, token);
                if (state is null || state.Confirmed.Count != 2)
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
