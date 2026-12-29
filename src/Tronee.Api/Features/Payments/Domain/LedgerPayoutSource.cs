using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Payments.Domain;

// Attribute untagged receipts to this ledger without replacing an existing source ID.
// The bound ledger verifies the immutable credit snapshot inside DepositProposal.Reconcile.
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

        return evidence with { SimulatedLedgerId = ledger.LedgerId };
    }
}
