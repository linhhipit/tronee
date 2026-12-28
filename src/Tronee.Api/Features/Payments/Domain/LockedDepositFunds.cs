namespace Tronee.Api.Features.Payments.Domain;

// Trusted caller reads fresh totals after locking the deposit. Complete means only
// accepted principal, disjoint commitments across proposals and known PAY-07B holds.
// Pending, unknown and retryable parts stay reserved. Fees never enter these totals.
internal readonly record struct LockedDepositFunds(Guid DepositId, Guid Revision, DisputeFunds Funds, bool IsComplete)
{
    public override string ToString() => nameof(LockedDepositFunds);

    // Local projection only. The caller owns serialization, approval and persistence.
    internal decimal? RemainingAfter(Guid depositId, Guid revision, decimal amount) =>
        IsComplete && depositId != Guid.Empty && depositId == DepositId && revision != Guid.Empty && revision == Revision
            ? Funds.RemainingAfter(amount)
            : null;
}
