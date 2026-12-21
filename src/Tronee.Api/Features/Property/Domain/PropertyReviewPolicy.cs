using System.Text;

namespace Tronee.Api.Features.Property.Domain;

internal enum PropertyReviewSubmission { Unknown, FirstProperty, AdditionalProperty }
internal enum PropertyEvidenceCheck
{
    Unknown,
    Checked,
    RequiresRescan,
    RequiresManualReview,
    Conflicting,
    ManuallyCleared,
    ManuallyConfirmedAdverse,
    RequiresReplacement
}

[Flags]
internal enum PropertyReviewPermission
{
    None = 0,
    VerifyLandlordApplication = 1,
    ApproveProperty = 2,
    ResolveEvidenceException = 4
}

internal enum PropertyReviewOutcome
{
    Applied,
    ResourceUnavailable,
    StaleVersion,
    StateConflict,
    EvidenceConflict,
    EvidenceNotReady,
    InvalidDecision
}

internal enum PropertyLocationGuard
{
    Unchanged,
    ResourceUnavailable,
    StaleVersion,
    OutsideScope,
    AddressLocked
}

// The caller resolves the current grant and MFA against the authenticated Admin session.
internal readonly record struct PropertyReviewActor(
    Guid UserId,
    PropertyActorRole Role,
    bool HasMfa = false,
    Guid? GrantedReviewPropertyId = null,
    PropertyReviewPermission Permissions = PropertyReviewPermission.None);

internal readonly record struct PropertyReviewLocation(
    string AddressLine,
    string WardCode,
    decimal Latitude,
    decimal Longitude);

internal sealed record PropertyReviewSnapshot(
    Guid PropertyId,
    Guid OwnerUserId,
    long Version,
    PropertyStatus Status,
    PropertyReviewSubmission Submission,
    PropertyReviewLocation Location,
    Guid CurrentEvidenceSnapshotId,
    bool IsDeleted = false,
    PropertyReviewResolution? Resolution = null);

internal sealed record PropertyReviewResolution(
    Guid AdminUserId,
    DateTimeOffset ReviewedAt,
    string Reason,
    Guid EvidenceSnapshotId,
    string? ExceptionReason = null);

// Screening, KYC and the documented rental authority are independent server-verified facts.
// Manual conclusions come from an authorized exception review of this evidence snapshot.
internal sealed record PropertyReviewEvidence(
    Guid PropertyId,
    Guid SnapshotId,
    bool IsComplete,
    PropertyEvidenceCheck Check,
    bool HasCurrentKyc,
    bool RentalAuthorityConfirmed);

internal readonly record struct PropertyReviewDecision(
    Guid PropertyId,
    long ExpectedVersion,
    Guid EvidenceSnapshotId,
    bool Approve,
    string? Reason,
    string? ExceptionReason = null);

internal sealed record RejectedPropertyApplication(
    Guid PropertyId,
    long Version,
    PropertyReviewLocation Location,
    Guid EvidenceSnapshotId,
    string Reason);

internal readonly record struct PropertyResubmission(
    Guid PropertyId,
    long ExpectedVersion,
    PropertyReviewLocation Location,
    Guid EvidenceSnapshotId);

// The caller validates the corrected submission and its private, property-scoped evidence.
internal readonly record struct PropertyResubmissionChecks(
    Guid PropertyId, Guid EvidenceSnapshotId, bool HasCurrentKyc, bool SubmissionIsComplete);

internal static class PropertyReviewPolicy
{
    internal const int MaximumExceptionReasonLength = 2000;

    internal static bool IsQueuedForReview(PropertyEvidenceCheck check) =>
        check is PropertyEvidenceCheck.Checked or PropertyEvidenceCheck.RequiresManualReview;

    // Limit the version to integers that clients can represent exactly.
    private const long MaximumVersion = 9_007_199_254_740_991;

    public static PropertyReviewOutcome Review(
        PropertyReviewActor actor,
        PropertyReviewSnapshot current,
        PropertyReviewDecision decision,
        PropertyReviewEvidence? evidence,
        DateTimeOffset reviewedAt,
        out PropertyReviewSnapshot updated)
    {
        updated = current;
        if (actor.UserId == Guid.Empty || actor.Role != PropertyActorRole.Admin || !actor.HasMfa ||
            actor.GrantedReviewPropertyId != decision.PropertyId || !TargetsCurrentProperty(current, decision.PropertyId))
        {
            return PropertyReviewOutcome.ResourceUnavailable;
        }

        var permission = current.Submission == PropertyReviewSubmission.FirstProperty
            ? PropertyReviewPermission.VerifyLandlordApplication
            : PropertyReviewPermission.ApproveProperty;
        var confirmedAdverse = evidence?.Check == PropertyEvidenceCheck.ManuallyConfirmedAdverse;
        if (!actor.Permissions.HasFlag(permission) ||
            (confirmedAdverse && !actor.Permissions.HasFlag(PropertyReviewPermission.ResolveEvidenceException)))
        {
            return PropertyReviewOutcome.ResourceUnavailable;
        }

        if (!MatchesVersion(current.Version, decision.ExpectedVersion))
        {
            return PropertyReviewOutcome.StaleVersion;
        }

        if (current.Status != PropertyStatus.Pending ||
            current.Submission is not (PropertyReviewSubmission.FirstProperty or PropertyReviewSubmission.AdditionalProperty) ||
            current.Resolution is not null || current.Version == MaximumVersion)
        {
            return PropertyReviewOutcome.StateConflict;
        }

        if (current.CurrentEvidenceSnapshotId == Guid.Empty || evidence is null)
        {
            return PropertyReviewOutcome.EvidenceNotReady;
        }

        if (decision.EvidenceSnapshotId != current.CurrentEvidenceSnapshotId ||
            evidence.SnapshotId != current.CurrentEvidenceSnapshotId || evidence.PropertyId != current.PropertyId)
        {
            return PropertyReviewOutcome.EvidenceConflict;
        }

        var exceptionApproval = decision.Approve &&
            evidence.Check is (PropertyEvidenceCheck.RequiresManualReview or PropertyEvidenceCheck.ManuallyCleared);
        var needsExceptionPermission = exceptionApproval || evidence.Check == PropertyEvidenceCheck.ManuallyCleared;
        if (needsExceptionPermission && !actor.Permissions.HasFlag(PropertyReviewPermission.ResolveEvidenceException))
        {
            return PropertyReviewOutcome.ResourceUnavailable;
        }

        if (!(IsQueuedForReview(evidence.Check) ||
                evidence.Check is PropertyEvidenceCheck.ManuallyCleared or PropertyEvidenceCheck.ManuallyConfirmedAdverse) ||
            (decision.Approve && (confirmedAdverse ||
                !(evidence.IsComplete && evidence.HasCurrentKyc && evidence.RentalAuthorityConfirmed))))
        {
            return PropertyReviewOutcome.EvidenceNotReady;
        }

        var exceptionReason = decision.ExceptionReason?.Trim();
        if (string.IsNullOrWhiteSpace(decision.Reason) || reviewedAt == default ||
            (exceptionApproval
                ? string.IsNullOrEmpty(exceptionReason) || exceptionReason.Contains('\0') ||
                    exceptionReason.EnumerateRunes().Count() > MaximumExceptionReasonLength
                : decision.ExceptionReason is not null))
        {
            return PropertyReviewOutcome.InvalidDecision;
        }

        updated = current with
        {
            Status = decision.Approve ? PropertyStatus.Hidden : PropertyStatus.Rejected,
            Version = current.Version + 1,
            Resolution = new(actor.UserId, reviewedAt, decision.Reason, evidence.SnapshotId, exceptionReason)
        };
        return PropertyReviewOutcome.Applied;
    }

    public static RejectedPropertyApplication? GetRejectedApplication(
        PropertyActor actor, Guid propertyId, PropertyReviewSnapshot current)
    {
        if (!CanAccessApplication(actor, current, propertyId) || current.Status != PropertyStatus.Rejected ||
            current.Resolution is not { } resolution)
        {
            return null;
        }

        return new(current.PropertyId, current.Version, current.Location, current.CurrentEvidenceSnapshotId, resolution.Reason);
    }

    // Persist the prior audit decision and evidence separately when committing the new version.
    public static PropertyReviewOutcome Resubmit(
        PropertyActor actor,
        PropertyReviewSnapshot current,
        PropertyResubmission submission,
        PropertyResubmissionChecks checks,
        out PropertyReviewSnapshot updated) => ApplySubmission(actor, current, submission, checks, null, out updated);

    public static PropertyReviewOutcome ReplacePendingEvidence(PropertyActor actor,
        PropertyReviewSnapshot current, PropertyResubmission submission, PropertyResubmissionChecks checks,
        PropertyEvidenceCheck currentCheck, out PropertyReviewSnapshot updated) =>
        ApplySubmission(actor, current, submission, checks, currentCheck, out updated);

    private static PropertyReviewOutcome ApplySubmission(PropertyActor actor,
        PropertyReviewSnapshot current, PropertyResubmission submission, PropertyResubmissionChecks checks,
        PropertyEvidenceCheck? currentCheck, out PropertyReviewSnapshot updated)
    {
        updated = current;
        if (!CanAccessApplication(actor, current, submission.PropertyId))
            return PropertyReviewOutcome.ResourceUnavailable;

        if (!MatchesVersion(current.Version, submission.ExpectedVersion))
            return PropertyReviewOutcome.StaleVersion;

        var allowed = currentCheck is null
            ? current.Status == PropertyStatus.Rejected && current.Resolution is not null
            : current.Status == PropertyStatus.Pending && current.Resolution is null &&
                currentCheck == PropertyEvidenceCheck.RequiresReplacement;
        if (!allowed || current.Version == MaximumVersion)
            return PropertyReviewOutcome.StateConflict;

        if (submission.EvidenceSnapshotId == Guid.Empty || submission.EvidenceSnapshotId == current.CurrentEvidenceSnapshotId ||
            submission.EvidenceSnapshotId != checks.EvidenceSnapshotId || submission.PropertyId != checks.PropertyId)
        {
            return PropertyReviewOutcome.EvidenceConflict;
        }

        if (!checks.HasCurrentKyc || !checks.SubmissionIsComplete)
            return PropertyReviewOutcome.EvidenceNotReady;

        var location = submission.Location;
        if (string.IsNullOrWhiteSpace(location.AddressLine) || string.IsNullOrWhiteSpace(location.WardCode) ||
            location.Latitude is < -90 or > 90 || location.Longitude is < -180 or > 180 ||
            decimal.Round(location.Latitude, 7) != location.Latitude ||
            decimal.Round(location.Longitude, 7) != location.Longitude)
        {
            return PropertyReviewOutcome.InvalidDecision;
        }

        updated = current with
        {
            Status = PropertyStatus.Pending,
            Version = current.Version + 1,
            Location = location,
            CurrentEvidenceSnapshotId = submission.EvidenceSnapshotId,
            Resolution = null
        };
        return PropertyReviewOutcome.Applied;
    }

    // proposed is the effective location after filling omitted fields from the current snapshot.
    public static PropertyLocationGuard CheckLandlordLocationChange(
        PropertyReviewActor actor,
        PropertyReviewSnapshot current,
        Guid propertyId,
        long expectedVersion,
        PropertyReviewLocation proposed)
    {
        if (actor.Role != PropertyActorRole.Landlord || actor.UserId != current.OwnerUserId ||
            !TargetsCurrentProperty(current, propertyId))
        {
            return PropertyLocationGuard.ResourceUnavailable;
        }

        if (!MatchesVersion(current.Version, expectedVersion))
        {
            return PropertyLocationGuard.StaleVersion;
        }

        if (current.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
        {
            return PropertyLocationGuard.OutsideScope;
        }

        return proposed == current.Location ? PropertyLocationGuard.Unchanged : PropertyLocationGuard.AddressLocked;
    }

    private static bool CanAccessApplication(PropertyActor actor, PropertyReviewSnapshot current, Guid propertyId) =>
        TargetsCurrentProperty(current, propertyId) && actor.UserId == current.OwnerUserId &&
        (current.Submission switch
        {
            PropertyReviewSubmission.FirstProperty => actor.HasTenantActions,
            PropertyReviewSubmission.AdditionalProperty => actor.Role == PropertyActorRole.Landlord,
            _ => false
        });

    private static bool TargetsCurrentProperty(PropertyReviewSnapshot current, Guid propertyId) =>
        propertyId != Guid.Empty && propertyId == current.PropertyId &&
        current.OwnerUserId != Guid.Empty && !current.IsDeleted;

    private static bool MatchesVersion(long current, long expected) =>
        current is >= 1 and <= MaximumVersion && expected == current;
}
