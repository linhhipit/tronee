namespace Tronee.Api.Features.Auth.Persistence;

/// <summary>Append-only. The database rejects changes to existing rows.</summary>
internal sealed class AdminAuditEvent
{
    public Guid Id { get; init; }
    public Guid ActorUserId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public required string Action { get; init; }
    public required string TargetType { get; init; }
    public Guid? TargetId { get; init; }
    public required string Reason { get; init; }
}

internal static class AdminAuditActions
{
    public const string AdminCreated = "admin-created";
    public const string PermissionGranted = "permission-granted";
    public const string MfaActivated = "mfa-activated";
    public const string MfaReset = "mfa-reset";
    public const string PropertyApplicationViewed = "property-application-viewed";
    public const string PropertyDocumentViewed = "property-document-viewed";
    public const string SampleInvoiceDisputeViewed = "sample-invoice-dispute-viewed";
    public const string SupportQueueViewed = "support-queue-viewed";
    public const string SupportCaseViewed = "support-case-viewed";
    public const string SupportCaseMoved = "support-case-moved";
    public const string SupportMessagesViewed = "support-messages-viewed";
    public const string SupportFileViewed = "support-file-viewed";
    public const string SupportJoined = "support-joined";
    public const string SupportReplied = "support-replied";
    public const string AmenityCreated = "amenity-created";
    public const string AmenityRenamed = "amenity-renamed";
    public const string AmenityScopeChanged = "amenity-scope-changed";
    public const string AmenityActivated = "amenity-activated";
    public const string AmenityDeactivated = "amenity-deactivated";
}
