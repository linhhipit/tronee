using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    // Private simulator only. Neither the grant nor the result can be supplied through HTTP.
    internal async Task<bool> RegisterAsync(Guid owner, PayoutAttempt attempt, CancellationToken token = default) =>
        await WithContractAsync<AttemptRow>(attempt.DepositId, owner, ContractSide.Landlord,
            async (tx, contract, ledger, invoices) =>
            {
                if (!ledger.Shares.TryGetValue(attempt.Part.PartId, out var share) ||
                    !ValidShare(share) || attempt.Part != share.Part ||
                    attempt.ProposalId != share.ProposalId || attempt.AttemptId == Guid.Empty)
                    return null;
                var latest = (await ReadOrProposeAsync(tx, contract, ledger, null, token))?.Proposal;
                if (latest is null)
                    return null;
                var prior = ledger.Rows.SingleOrDefault(row => row.AttemptId == attempt.AttemptId);
                if (prior is not null)
                    return prior.PartId == share.Part.PartId && prior.ProposalId == attempt.ProposalId ? prior : null;
                if (latest.ProposalId != attempt.ProposalId || invoices != "Clear" || !Fits(share, contract, latest, ledger.Balance) ||
                    payouts.Reports.ContainsKey(attempt.AttemptId) ||
                    ledger.Receipts.Any(x => x.AttemptId == attempt.AttemptId || x.PartId == share.Part.PartId) ||
                    ledger.InFlight is not null)
                    return null;
                var state = await ReadResponsesAsync(contract, latest, null, token);
                if (state is null || state.Confirmed.Count != 2 || state.Objections.Count != 0 ||
                    state.LastConfirmation is not { } confirmed || confirmed > share.ApprovedAt)
                    return null;

                var final = share.Part.Amount == ledger.Balance.Total - ledger.Balance.LandlordReceived - ledger.Balance.TenantReceived;
                if (share.Final != final)
                    return null;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "SamplePayoutAttempts" ("AttemptId", "DepositId", "Revision", "ProposalId", "PartId",
                        "RecipientId", "Amount", "ApproverId", "ApprovedAt", "Status")
                    VALUES ({attempt.AttemptId}, {attempt.DepositId}, {latest.Revision}, {latest.ProposalId}, {share.Part.PartId},
                        {share.Part.RecipientId}, {share.Part.Amount}, {share.ApproverId}, {share.ApprovedAt}, 'Pending')
                    """, token);
                await AuditAsync(attempt.AttemptId, token);
                if (final)
                    await StartSettlementAsync(contract, share, attempt.AttemptId, token);
                return (await AttemptsAsync(attempt.DepositId, token)).Single(row => row.AttemptId == attempt.AttemptId);
            }, token) is not null;

    internal async Task<bool> ReconcileAsync(Guid owner, Guid attemptId, CancellationToken token = default) =>
        await WithContractAsync<AttemptRow>(key.DepositId, owner, ContractSide.Landlord,
            async (tx, contract, ledger, _) =>
            {
                if (!payouts.Reports.TryGetValue(attemptId, out var report) ||
                    ledger.Rows.SingleOrDefault(x => x.AttemptId == attemptId) is not { } row ||
                    await ReadOrProposeAsync(tx, contract, ledger, null, token) is null)
                    return null;

                // A late objection stops new attempts, never lookup of an existing attempt.
                var share = ledger.Shares[row.PartId];
                var attempt = new PayoutAttempt(key.DepositId, row.ProposalId, share.Part, attemptId);
                var observation = report.Observation;
                if (observation.Attempt != attempt || observation.Status == PayoutStatus.Pending ||
                    (observation.Status == PayoutStatus.Succeeded) != report.ReceiptId.HasValue ||
                    report.ReceiptId == Guid.Empty ||
                    (observation.Status is PayoutStatus.Succeeded or PayoutStatus.Failed) != observation.Fee.HasValue)
                    return null;
                var simulator = DepositPayoutReconciliation.Open(key.DepositId, row.ProposalId, row.Amount, [share.Part], false);
                if (simulator is null || simulator.RecordAttempt(attempt, false) != PayoutChange.Applied)
                    return null;
                simulator.Observe(attempt, Enum.Parse<PayoutStatus>(row.Status), row.Fee, false);
                var change = simulator.Observe(attempt, observation.Status, observation.Fee, false);
                if (change == PayoutChange.Replay)
                    return row;
                if (change != PayoutChange.Applied)
                    return null;

                if (report.ReceiptId is { } receipt)
                {
                    if (ledger.Receipts.Any(r => r.ReceiptId == receipt))
                        return null;
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "SampleReceipts" ("DepositId", "Revision", "ProposalId", "PartId", "AttemptId",
                            "RecipientId", "Amount", "ReceiptId")
                        VALUES ({key.DepositId}, {row.Revision}, {row.ProposalId}, {row.PartId}, {attemptId},
                            {row.RecipientId}, {row.Amount}, {receipt})
                        """, token);
                }
                var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "SamplePayoutAttempts" SET "Status" = {observation.Status.ToString()},
                        "ReceiptId" = {report.ReceiptId}, "Fee" = {observation.Fee}
                    WHERE "AttemptId" = {attemptId} AND "Status" = {row.Status}
                    """, token);
                if (updated != 1)
                    throw new InvalidOperationException("Lost the locked sample attempt.");
                await AuditAsync(attemptId, token);
                if (report.ReceiptId.HasValue &&
                    row.Amount == ledger.Balance.Total - ledger.Balance.LandlordReceived - ledger.Balance.TenantReceived)
                {
                    await FinishSettlementAsync(contract, row, token);
                    tx.Enqueue(new SampleDepositSettled(key.DepositId, row.ProposalId));
                }
                return row;
            }, token) is not null;
}
