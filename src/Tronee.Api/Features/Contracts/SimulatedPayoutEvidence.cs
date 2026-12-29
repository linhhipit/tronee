using System.Collections.Immutable;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Contracts;

// Only a trusted, authorized simulator may implement this port. Under the same transaction,
// lock the deposit and current holds (including both sides of PAY-07B) through commit.
// Audit the immutable proposal revision, approved part mapping, attempts, actual credits
// and fees separately. Enforce unique identities across settlements. A canonical aggregate
// reference must identify exactly one immutable set of linked receipts, never a single leg.
internal interface ISimulatedPayoutSource
{
    Task<SimulatedPayoutEvidence?> ReadAsync(IRentalTransaction transaction, Guid contractId, Guid depositId,
        Guid proposalId, CancellationToken cancellationToken);
}

// The first registered attempt binds a proposal to one live simulator ledger.
// Receipt metadata alone cannot attest that an attempt actually succeeded.
internal interface ISimulatedPayoutLedger
{
    Guid LedgerId { get; }
    bool Confirms(Guid depositId, Guid proposalId, ImmutableHashSet<SimulatedCredit> credits);
}

internal enum SimulatedCreditStatus { Unknown, Pending, Failed, Succeeded }

internal sealed record SimulatedCredit(Guid PartId, Guid AttemptId, string ReceiptReference,
    Guid RecipientUserId, decimal AmountReceived, SimulatedCreditStatus Status);

internal sealed record SimulatedPayoutPart(Guid PartId, DepositAllocation Approved, Guid AttemptId,
    SimulatedCredit? Credit);

internal sealed record SimulatedPayoutEvidence(Guid ContractId, Guid DepositId, Guid ProposalId,
    string AggregateReference, bool FullSettlement, bool FinanciallyBlocked, bool RequiresReview,
    IReadOnlyList<SimulatedPayoutPart> Parts)
{
    internal Guid? SimulatedLedgerId { get; init; }

    internal ImmutableHashSet<SimulatedCredit>? ValidateCredits(Guid contractId, Guid depositId, DepositProposal proposal)
    {
        if (ContractId != contractId || DepositId != depositId || ProposalId != proposal.Id ||
            SimulatedLedgerId != proposal.SimulatedLedger?.LedgerId ||
            !FullSettlement || FinanciallyBlocked || RequiresReview || string.IsNullOrWhiteSpace(AggregateReference) ||
            Parts is not { Count: var count } || count <= 0 || count != proposal.Allocations.Count)
        {
            return null;
        }

        var remaining = proposal.Allocations.ToHashSet();
        var parts = new HashSet<Guid>();
        var attempts = new HashSet<Guid>();
        var receipts = new HashSet<string>(StringComparer.Ordinal) { AggregateReference };
        var credits = ImmutableHashSet.CreateBuilder<SimulatedCredit>();
        foreach (var part in Parts)
        {
            if (part?.Credit is not { Status: SimulatedCreditStatus.Succeeded } credit ||
                part.PartId == Guid.Empty || !parts.Add(part.PartId) || credit.PartId != part.PartId ||
                part.AttemptId == Guid.Empty || !attempts.Add(part.AttemptId) || credit.AttemptId != part.AttemptId ||
                string.IsNullOrWhiteSpace(credit.ReceiptReference) || !receipts.Add(credit.ReceiptReference) ||
                !remaining.Remove(part.Approved) || credit.RecipientUserId != part.Approved.RecipientUserId ||
                credit.AmountReceived != part.Approved.Amount)
            {
                return null;
            }

            credits.Add(credit with { });
        }

        return remaining.Count == 0 ? credits.ToImmutable() : null;
    }
}
