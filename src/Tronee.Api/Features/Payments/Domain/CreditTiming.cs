namespace Tronee.Api.Features.Payments.Domain;

internal enum CreditSource { Unknown, Bank, Provider }
internal enum CreditQuantization { Unknown, Exact, FloorUtc, PrecisionLost }
internal enum CreditTiming { NeedsReview, WithinWindow, OutsideWindow }
internal enum CreditIssue { None, Unverified, Unbound, IncompleteTimeline, UnsafePrecision, StraddlesBoundary }

// Only the trusted verifier may supply this snapshot of a receiving-account credit.
// EvidenceId refers to the source attestation. Never bind this type from a webhook.
// Quantization and resolution describe CreditedAt independently of the original transfer.
internal sealed record VerifiedCredit(Guid EvidenceId, CreditSource Source, Guid ReceivingAccountId,
    Transfer Transfer, DateTimeOffset? CreditedAt, DateTimeOffset? VerifiedAt,
    CreditQuantization Quantization, long? ResolutionNanoseconds);

// A time assessment cannot clear PAY-07B or authorize recognition, even on a replay.
// T05 separately checks the state at the deadline and the verification window.
internal sealed record CreditAssessment(CreditObservation Observation, VerifiedCredit? Evidence,
    CreditTiming Timing, CreditIssue Issue, DateTimeOffset? Earliest, DateTimeOffset? Latest);

// Use the stored deadline and restored C/O/R. A missing tick remainder stays null.
// ObservedAt is the store's observation, independent of webhook delivery and verification.
internal sealed record CreditObservation(Transfer Transfer, Guid ReceivingAccountId,
    DateTimeOffset? CreatedAt, DateTimeOffset? Deadline, DateTimeOffset? OccurredAt, DateTimeOffset? ObservedAt)
{
    internal CreditAssessment Assess(VerifiedCredit? evidence)
    {
        CreditAssessment Review(CreditIssue issue) => new(this, evidence, CreditTiming.NeedsReview, issue, null, null);

        if (evidence is null || evidence.EvidenceId == Guid.Empty ||
            evidence.Source is not (CreditSource.Bank or CreditSource.Provider) ||
            evidence.VerifiedAt is not { } verified || !IsRepresentable(verified))
            return Review(CreditIssue.Unverified);

        if (ReceivingAccountId == Guid.Empty || evidence.ReceivingAccountId != ReceivingAccountId ||
            Transfer.ConnectionId == Guid.Empty || string.IsNullOrWhiteSpace(Transfer.ExternalTransactionId) ||
            Transfer.Direction != TransferDirection.Incoming || evidence.Transfer != Transfer)
            return Review(CreditIssue.Unbound);

        if (CreatedAt is not { } created || Deadline is not { } deadline ||
            OccurredAt is not { } occurred || ObservedAt is not { } observed ||
            evidence.CreditedAt is not { } credited || !IsRepresentable(credited) ||
            !IsRepresentable(created) || !IsRepresentable(deadline) ||
            !IsRepresentable(occurred) || !IsRepresentable(observed) ||
            occurred != Transfer.OccurredAt || created > deadline)
            return Review(CreditIssue.IncompleteTimeline);

        var first = credited.ToUniversalTime();
        if (!TryLastInstant(first, evidence, out var last))
            return Review(CreditIssue.UnsafePrecision);

        var end = deadline < observed ? deadline : observed;
        if (end < created || last < created || first > end)
            return new(this, evidence, CreditTiming.OutsideWindow, CreditIssue.None, first, last);
        if (first >= created && last <= end)
            return new(this, evidence, CreditTiming.WithinWindow, CreditIssue.None, first, last);

        return new(this, evidence, CreditTiming.NeedsReview, CreditIssue.StraddlesBoundary, first, last);
    }

    // The first microsecond cannot round-trip through the payment store (negative infinity).
    private static bool IsRepresentable(DateTimeOffset value) => value.UtcTicks >= TimeSpan.TicksPerMicrosecond;

    private static bool TryLastInstant(DateTimeOffset first, VerifiedCredit evidence, out DateTimeOffset last)
    {
        last = first;
        const int nanosecondsPerTick = 100;
        if (evidence.ResolutionNanoseconds is not long resolution || resolution <= 0 ||
            resolution % nanosecondsPerTick != 0)
            return false;

        var ticks = resolution / nanosecondsPerTick;
        if (evidence.Quantization == CreditQuantization.Exact)
            return ticks == 1;

        // Only a verified floor on the UTC tick grid is supported. The upper edge is exclusive.
        if (evidence.Quantization != CreditQuantization.FloorUtc || first.UtcTicks % ticks != 0 ||
            ticks - 1 > DateTimeOffset.MaxValue.UtcTicks - first.UtcTicks)
            return false;

        last = first.AddTicks(ticks - 1);
        return true;
    }
}
