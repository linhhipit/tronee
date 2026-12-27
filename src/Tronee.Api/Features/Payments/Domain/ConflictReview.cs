using System.Collections.Immutable;

namespace Tronee.Api.Features.Payments.Domain;

internal sealed record ConflictReviewRow(Guid Id, Transfer Report, ConflictReviewLink? Link = null);
internal sealed record ConflictReviewLink(Guid RequestId, Guid ConnectionId, string ReferenceCode, PaymentScope Scope);
internal sealed record ConflictReviewEvidence(ConflictReviewRow Original, ImmutableArray<ConflictReviewRow> Variants);
internal sealed record ConflictReviewBasis(Guid Id, ConflictReviewEvidence Evidence, PaymentScope Selected, string Reason);
internal sealed record ConflictReviewAccess(Guid Actor, Guid Session, Guid TransactionId, Guid ConnectionId,
    Guid GrantId, DateTimeOffset GrantedAt, DateTimeOffset? GrantRevokedAt, DateTimeOffset ExpiresAt,
    DateTimeOffset? SessionRevokedAt, DateTimeOffset? MfaVerifiedAt, bool ActiveEnrollment);

// Trusted server adapter only. Resolve the verified Admin from the live session and require an active
// MFA enrollment with a credential. Return null unless the current grant covers this exact operation,
// case and choice. The basis comes from independent, immutable verification records.
internal interface IConflictReviewAuthority
{
    ConflictReviewAccess? ForDetermination(Guid actor, Guid session, ConflictReviewEvidence current,
        PaymentScope selected, DateTimeOffset now);
    ConflictReviewBasis? VerifiedBasis(Guid id);
}

internal sealed record ConflictReviewProposal(Guid Actor, Guid Session, Guid GrantId, DateTimeOffset CheckedAt,
    ConflictReviewBasis Basis);
internal enum ConflictReviewStatus { Denied, Invalid, Replay, Conflict, Proposed }
internal sealed record ConflictReviewResult(ConflictReviewStatus Status, ConflictReviewProposal? Proposal = null);

internal static class ConflictReview
{
    internal static ConflictReviewResult Check(IConflictReviewAuthority authority, Guid actor, Guid session,
        DateTimeOffset now, ConflictReviewEvidence current, ConflictReviewBasis reviewed, ConflictReviewProposal? latest)
    {
        if (authority is null || actor == Guid.Empty || session == Guid.Empty || now == default)
            return new(ConflictReviewStatus.Denied);

        var grant = authority.ForDetermination(actor, session, current, reviewed.Selected, now);
        if (grant is null || grant.Actor != actor || grant.Session != session ||
            grant.TransactionId != current.Original.Id || grant.ConnectionId != current.Original.Report.ConnectionId ||
            grant.GrantId == Guid.Empty || grant.GrantedAt > now || grant.GrantRevokedAt is not null ||
            grant.ExpiresAt <= now || grant.SessionRevokedAt is not null ||
            !grant.ActiveEnrollment || grant.MfaVerifiedAt is not { } mfa || mfa > now)
            return new(ConflictReviewStatus.Denied);

        if (reviewed.Id == Guid.Empty || string.IsNullOrWhiteSpace(reviewed.Reason) ||
            !reviewed.Selected.IsValid || !Valid(current, reviewed.Selected) ||
            !SameSet(current, reviewed.Evidence) ||
            authority.VerifiedBasis(reviewed.Id) is not { } verified || !SameBasis(verified, reviewed))
            return new(ConflictReviewStatus.Invalid);

        if (latest is not null)
        {
            var previous = latest.Basis;
            if (SameSet(current, previous.Evidence))
                return new(latest.Actor == actor && SameBasis(previous, reviewed)
                    ? ConflictReviewStatus.Replay : ConflictReviewStatus.Conflict);

            // Only append-only growth permits a fresh review. Never edit or reuse the previous verification.
            if (previous.Id == reviewed.Id || previous.Evidence.Original != current.Original ||
                previous.Evidence.Variants.Length >= current.Variants.Length ||
                !previous.Evidence.Variants.ToHashSet().IsSubsetOf(current.Variants))
                return new(ConflictReviewStatus.Conflict);
        }

        return new(ConflictReviewStatus.Proposed, new(actor, session, grant.GrantId, now, verified));
    }

    private static bool SameBasis(ConflictReviewBasis left, ConflictReviewBasis right) =>
        left.Id == right.Id && left.Selected == right.Selected && left.Reason == right.Reason &&
        SameSet(left.Evidence, right.Evidence);

    private static bool SameSet(ConflictReviewEvidence left, ConflictReviewEvidence right) =>
        left.Original == right.Original && !left.Variants.IsDefault && !right.Variants.IsDefault &&
        left.Variants.Length == right.Variants.Length && left.Variants.ToHashSet().SetEquals(right.Variants);

    private static bool Valid(ConflictReviewEvidence current, PaymentScope selected)
    {
        var first = current.Original.Report;
        if (current.Variants.IsDefaultOrEmpty || first.ConnectionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(first.ExternalTransactionId))
            return false;

        var ids = new HashSet<Guid>();
        var reports = new HashSet<Transfer>();
        var found = false;
        foreach (var row in current.Variants.Prepend(current.Original))
        {
            var report = row.Report;
            if (row.Id == Guid.Empty || !ids.Add(row.Id) || !reports.Add(report) ||
                report.ConnectionId != first.ConnectionId || report.ExternalTransactionId != first.ExternalTransactionId ||
                report.Amount <= 0 || string.IsNullOrWhiteSpace(report.Currency) ||
                report.OccurredAt == default || !Enum.IsDefined(report.Direction))
                return false;

            if (row.Link is { } link && (link.RequestId == Guid.Empty || link.ConnectionId != first.ConnectionId ||
                string.IsNullOrWhiteSpace(link.ReferenceCode) || link.ReferenceCode != report.ReferenceCode || !link.Scope.IsValid))
                return false;

            found |= report.Scope == selected || row.Link?.Scope == selected;
        }
        return found;
    }
}
