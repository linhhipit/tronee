using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Payments.Domain;

// The trusted source verifies receipts and current financial holds. Under the same lock,
// bind each receipt to a successful attempt in the simulator before T06 checks the proposal.
internal sealed class LedgerPayoutSource(DepositPayoutReconciliation ledger, ISimulatedPayoutSource source)
    : ISimulatedPayoutSource
{
    public async Task<SimulatedPayoutEvidence?> ReadAsync(IRentalTransaction transaction, Guid contractId,
        Guid depositId, Guid proposalId, CancellationToken cancellationToken)
    {
        var evidence = await source.ReadAsync(transaction, contractId, depositId, proposalId, cancellationToken);
        if (evidence?.Parts is null || evidence.ContractId != contractId || evidence.DepositId != depositId ||
            evidence.ProposalId != proposalId || !ledger.RequiresContract || !ledger.AllocationComplete ||
            (evidence.SimulatedLedgerId is { } bound && bound != ledger.LedgerId))
            return null;

        var expected = ledger.Attempts.Where(x => x.Status == PayoutStatus.Succeeded)
            .Select(x => x.Attempt).ToHashSet();
        var parts = evidence.Parts.ToArray();
        foreach (var part in parts)
        {
            if (part?.Approved is not { } approved ||
                !expected.Remove(new PayoutAttempt(depositId, proposalId,
                    new(part.PartId, approved.RecipientUserId, approved.Amount), part.AttemptId)))
                return null;
        }

        // Validation must consume the exact same snapshot, even if the source collection can change.
        return expected.Count == 0 ? evidence with { Parts = parts, SimulatedLedgerId = ledger.LedgerId } : null;
    }
}
