using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    // Only the fixture can authorize the final transfer and record its successful reconciliation.
    internal const string SettlementSchema = """
        CREATE TABLE "SampleSettlements" (
            "DepositId" uuid PRIMARY KEY,
            "ProposalId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "AttemptId" uuid NOT NULL UNIQUE REFERENCES "SamplePayoutAttempts" ("AttemptId"),
            "SettledAt" timestamptz,
            FOREIGN KEY ("DepositId", "Revision", "ProposalId")
                REFERENCES "SampleProposals" ("ContractId", "Revision", "ProposalId")
        )
        """;

    private sealed record Settlement(Guid ProposalId, int Revision, Guid AttemptId, DateTimeOffset? SettledAt);

    private async Task<Ledger?> ReadLedgerAsync(IContractTransaction tx, RentalContract contract, CancellationToken token)
    {
        var held = contract.ExpectedHeldDepositAmount;
        if (held <= 0 || !await db.Set<BankTransactionRow>().AnyAsync(row => row.Id == key.TransactionId, token))
            return null;
        await new PaymentStore(db).LockClassifiedHistoryAsync(key.TransactionId, token);
        var decision = await ((IDepositDecisionLock)tx.Rental).LockDepositAsync(key.DepositId, token);
        if (!decision.HasContract || decision.Deposit?.Status is not (RentalDepositStatus.Held or RentalDepositStatus.Settled) ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.ConnectionId == key.ConnectionId &&
                row.Direction == TransferDirection.Outgoing, token))
            return null;

        var settled = decision.Deposit.Status == RentalDepositStatus.Settled;
        var source = new SampleCreditLookup(db, fund, key, history);
        var credit = settled ? await source.ReadSettledAsync(token) : await source.ReadAsync(token);
        if (credit is null || credit.Id != key.TransactionId || credit.RentalRequestId != key.DepositId || credit.Amount != held)
            return null;

        var ledger = await ReadBalanceAsync(contract, held, token);
        if (ledger is null || settled != FullyPaid(ledger))
            return null;
        var evidence = await db.Database.SqlQuery<Settlement>($"""
            SELECT "ProposalId", "Revision", "AttemptId", "SettledAt"
            FROM "SampleSettlements" WHERE "DepositId" = {key.DepositId}
            """).SingleOrDefaultAsync(token);
        // Reconstruct each authorization against the balance when it was registered.
        // A failed final attempt may be followed by a retry or a new split.
        var remaining = held - ledger.Balance.LandlordReceived - ledger.Balance.TenantReceived;
        AttemptRow? final = null;
        foreach (var row in ledger.Rows.AsEnumerable().Reverse())
        {
            if (row.Status == "Succeeded")
                remaining += row.Amount;
            if (row.Amount > remaining || ledger.Shares[row.PartId].Final != (row.Amount == remaining))
                return null;
            if (row.Amount == remaining)
                final ??= row;
        }
        if (evidence is null)
            return final is null && !settled && contract.Status != RentalContractStatus.Completed ? ledger : null;
        if (contract.Status != RentalContractStatus.Completed || final is null || final.AttemptId != evidence.AttemptId ||
            evidence.ProposalId != final.ProposalId || evidence.Revision != final.Revision ||
            settled != (final.Status == "Succeeded") || settled != evidence.SettledAt.HasValue ||
            settled && (ledger.InFlight is not null || evidence.SettledAt != decision.Deposit.UpdatedAt))
            return null;
        return ledger;
    }

    private static bool FullyPaid(Ledger ledger) =>
        ledger.Balance.Total == ledger.Balance.LandlordReceived + ledger.Balance.TenantReceived;

    private async Task StartSettlementAsync(RentalContract contract, SampleShare share, Guid attemptId, CancellationToken token)
    {
        var recorded = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SampleSettlements" ("DepositId", "ProposalId", "Revision", "AttemptId")
            VALUES ({share.DepositId}, {share.ProposalId}, {share.Revision}, {attemptId})
            ON CONFLICT ("DepositId") DO UPDATE SET "AttemptId" = EXCLUDED."AttemptId",
                "ProposalId" = EXCLUDED."ProposalId", "Revision" = EXCLUDED."Revision"
            WHERE "SampleSettlements"."Revision" <= EXCLUDED."Revision" AND "SampleSettlements"."SettledAt" IS NULL
            """, token);
        if (recorded != 1)
            throw new InvalidOperationException("Conflicting sample settlement.");
        contract.CompleteHandover();
    }

    private async Task FinishSettlementAsync(RentalContract contract, AttemptRow row, CancellationToken token)
    {
        var ticks = clock.GetUtcNow().UtcTicks;
        var now = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        if (contract.Status != RentalContractStatus.Completed || now < row.ApprovedAt ||
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "SampleSettlements" SET "SettledAt" = {now}
                WHERE "DepositId" = {key.DepositId} AND "AttemptId" = {row.AttemptId} AND "SettledAt" IS NULL
                """, token) != 1 ||
            await db.Set<RentalDepositRow>().Where(d => d.RentalRequestId == key.DepositId && d.Status == RentalDepositStatus.Held)
                .ExecuteUpdateAsync(update => update.SetProperty(d => d.Status, RentalDepositStatus.Settled)
                    .SetProperty(d => d.UpdatedAt, now), token) != 1 ||
            await ReadBalanceAsync(contract, contract.ExpectedHeldDepositAmount, token) is not { } result ||
            !FullyPaid(result))
            throw new InvalidOperationException("Incomplete sample settlement.");
    }
}
