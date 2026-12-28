using System.Collections.Immutable;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Payments.Domain;

internal enum CreditBindingResult { NeedsReview, EvidenceMatched }

internal sealed record CreditSourceIdentity(CreditSource Kind, Guid IssuerId, Guid ConfigurationVersion,
    Guid ConnectionId);

internal sealed record CreditBindingKey(Guid TransactionId, Guid RequestId, Guid DepositId,
    Guid ConnectionId, string ExternalTransactionId, Guid EvidenceId, Guid Version,
    CreditSourceIdentity? PinnedSource);

internal sealed record CreditBindingRequest(Guid Id, Guid ConnectionId, string ReferenceCode,
    PaymentScope Scope, decimal Amount, DateTimeOffset? CreatedAt);

internal sealed record CreditSourceEntry(Guid EvidenceId, CreditSourceIdentity? Source, VerifiedCredit? Evidence);

internal sealed record CreditSourceHistory(Guid TransactionId, Guid ConnectionId, string ExternalTransactionId,
    Guid Version, int? ReceiptCount, int? PendingCount, ImmutableArray<CreditSourceEntry?> Entries)
{
    internal bool Matches(CreditBindingKey key, VerifiedCredit proof)
    {
        if (key.EvidenceId == Guid.Empty || TransactionId != key.TransactionId || Version != key.Version ||
            ConnectionId != key.ConnectionId || ExternalTransactionId != key.ExternalTransactionId ||
            PendingCount != 0 || Entries.IsDefaultOrEmpty || ReceiptCount != Entries.Length)
            return false;

        // No equivalence rule exists for distinct attestations. Compare every original
        // proof by value, including the UTC ticks of occurrence, credit and verification.
        foreach (var entry in Entries)
        {
            if (entry is null || entry.EvidenceId != key.EvidenceId || entry.Source != key.PinnedSource ||
                entry.Evidence != proof)
                return false;
        }
        return true;
    }
}

// Observation uses the original transaction and the account resolved from its connection.
// ConflictCount covers the original and all related obligations. Unknown history stays null.
internal sealed record CreditBindingSnapshot(Guid Version, Guid TransactionId, Guid? LinkedRequestId,
    TransferReview Review, int? ConflictCount, CreditObservation Observation, VerifiedCredit? Evidence,
    CreditBindingRequest Request, RentalDeposit Deposit, decimal DepositAmount, Guid FundAccountId,
    CreditSourceIdentity? AuthenticatedSource, CreditSourceHistory? SourceHistory);

// Server-only, never bound from a callback. Read authenticated evidence and current stored
// facts together. Load AuthenticatedSource from the attestation independently of the
// server's prior pin. Include every authenticated receipt for the connection and external
// transaction ID, even replays and other evidence IDs. Load each receipt's own proof with
// its original VerifiedAt, never the time of a later recheck. Count receipts independently of the
// projection. Return null if coverage is uncertain. Change Version on any fact/history change.
internal interface ICreditBindingSource
{
    CreditBindingSnapshot? Read(CreditBindingKey key);
}

internal sealed record MatchedCredit(CreditBindingKey Key, DepositCreditInterval Interval);

// Evidence only. Rental owns the decision at the deadline and after release.
internal static class CreditBinding
{
    internal static CreditBindingResult Assess(CreditBindingKey key, ICreditBindingSource source) =>
        Match(key, source) is null ? CreditBindingResult.NeedsReview : CreditBindingResult.EvidenceMatched;

    // Call directly when the interval is needed. A second read could see a different history.
    internal static MatchedCredit? Match(CreditBindingKey key, ICreditBindingSource source)
    {
        if (key.Version == Guid.Empty || key.TransactionId == Guid.Empty || key.RequestId == Guid.Empty ||
            key.DepositId == Guid.Empty || key.PinnedSource is not { } pinned ||
            pinned.IssuerId == Guid.Empty || pinned.ConfigurationVersion == Guid.Empty ||
            pinned.ConnectionId != key.ConnectionId || source.Read(key) is not
            {
                ConflictCount: 0,
                SourceHistory: { } history,
                Review: TransferReview.Candidate,
                Evidence: { } proof,
                Request: { Scope: { } scope, CreatedAt: { } created } request,
                Deposit: { } deposit,
                Observation: { Transfer: { } transfer } observation
            } snapshot)
            return null;

        if (snapshot.AuthenticatedSource != pinned || proof.Source != pinned.Kind ||
            snapshot.Version != key.Version || snapshot.TransactionId != key.TransactionId ||
            snapshot.LinkedRequestId != request.Id || request.Id != key.RequestId ||
            proof.EvidenceId != key.EvidenceId || transfer.ConnectionId != key.ConnectionId ||
            transfer.ExternalTransactionId != key.ExternalTransactionId ||
            snapshot.FundAccountId != observation.ReceivingAccountId ||
            deposit.RentalRequestId != key.DepositId || scope.RentalDepositId != key.DepositId ||
            request.Amount != snapshot.DepositAmount || string.IsNullOrWhiteSpace(request.ReferenceCode) ||
            observation.CreatedAt != created || created < deposit.CreatedAt ||
            observation.Deadline != deposit.PaymentDeadlineAt)
            return null;

        // Even a legitimate configuration rotation needs review for the same transaction.
        if (!history.Matches(key, proof))
            return null;

        var assessment = observation.Assess(proof);
        if (assessment.Timing != CreditTiming.WithinWindow ||
            assessment.Earliest is not { } earliest || assessment.Latest is not { } latest ||
            proof.VerifiedAt is not { } verified || latest > verified)
            return null;

        if (transfer.Assess(request.ConnectionId, request.ReferenceCode, scope, request.Amount,
            created, deposit.PaymentDeadlineAt) != TransferReview.Candidate)
            return null;

        return new(key, new(snapshot.TransactionId, deposit.RentalRequestId, snapshot.Version,
            earliest, latest, verified.ToUniversalTime()));
    }
}
