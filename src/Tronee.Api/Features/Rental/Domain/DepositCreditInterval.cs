namespace Tronee.Api.Features.Rental.Domain;

internal enum CreditTiming
{
    Invalid, PendingReport, Review, OutsidePaymentWindow, OutsideVerificationWindow,
    AfterRelease, AlreadyProcessed, InWindow
}

// WindowEnded is a clock observation for RENT-11, never an instruction to release.
internal readonly record struct CreditAssessment(CreditTiming Timing, bool WindowEnded);

// T08 owns source, amount, order and history checks. EvidenceVersion identifies
// the immutable attestation, not the time at which T05 read it.
internal sealed record DepositCreditInterval(
    Guid TransactionId, Guid RentalRequestId, Guid EvidenceVersion,
    DateTimeOffset Earliest, DateTimeOffset Latest, DateTimeOffset VerifiedAt)
{
    // Assess one transaction and all its replays from one consistent read.
    // A positive pending signal is distinct from unavailable or malformed evidence.
    internal static CreditAssessment Assess(RentalDeposit deposit, IReadOnlyList<DepositCreditInterval>? copies,
        bool? unresolvedAtDeadline, DateTimeOffset now, bool hasPendingReport)
    {
        if (deposit.RentalRequestId == Guid.Empty || deposit.CreatedAt == default ||
            deposit.PaymentDeadlineAt <= deposit.CreatedAt || deposit.UpdatedAt < deposit.CreatedAt ||
            deposit.UpdatedAt > now || !Enum.IsDefined(deposit.Status) || copies is null)
            return new(CreditTiming.Invalid, false);

        var credit = copies.Count == 0 ? null : copies[0];
        if (copies.Count == 0)
        {
            if (!hasPendingReport)
                return new(CreditTiming.Invalid, false);
        }
        else if (credit is null || credit.TransactionId == Guid.Empty || credit.EvidenceVersion == Guid.Empty ||
            credit.RentalRequestId != deposit.RentalRequestId || credit.Earliest == default ||
            credit.Earliest > credit.Latest ||
            credit.Latest > credit.VerifiedAt || credit.VerifiedAt > now ||
            copies.Any(copy => copy is null || copy != credit || copy.Earliest.Offset != TimeSpan.Zero ||
                copy.Latest.Offset != TimeSpan.Zero || copy.VerifiedAt.Offset != TimeSpan.Zero))
            return new(CreditTiming.Invalid, false);

        if (deposit.Status is RentalDepositStatus.Expired or RentalDepositStatus.Cancelled)
            return new(CreditTiming.AfterRelease, false);
        if (deposit.Status != RentalDepositStatus.PendingPayment)
            return new(CreditTiming.AlreadyProcessed, false);

        var ended = deposit.HasReconciliationWindowEnded(now);
        if (credit is null)
            return new(CreditTiming.PendingReport, ended);

        var deadline = deposit.PaymentDeadlineAt;
        if (credit.Latest < deposit.CreatedAt || credit.Earliest > deadline)
            return new(CreditTiming.OutsidePaymentWindow, ended);
        if (credit.Earliest < deposit.CreatedAt || credit.Latest > deadline)
            return new(CreditTiming.Review, ended);

        if (credit.VerifiedAt > deadline)
        {
            if (deposit.HasReconciliationWindowEnded(credit.VerifiedAt) || unresolvedAtDeadline == false)
                return new(CreditTiming.OutsideVerificationWindow, ended);
            if (unresolvedAtDeadline is null)
                return new(CreditTiming.Review, ended);
        }

        return new(hasPendingReport ? CreditTiming.PendingReport : CreditTiming.InWindow, ended);
    }
}
