namespace Tronee.Api.Features.Kyc;

internal static class KycSessionStatuses
{
    public const string Starting = "Starting";
    public const string InProgress = "InProgress";
    public const string NeedsReview = "NeedsReview";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
}

internal sealed class UserIdentityRow
{
    public Guid UserId { get; init; }
    public required string Provider { get; set; }
    public required string ProviderReference { get; set; }
    public required string LegalName { get; set; }
    public required string DocumentType { get; set; }
    public required string IssuingCountry { get; set; }
    public required byte[] DocumentNumberCiphertext { get; set; }
    public required string DocumentEncryptionKeyId { get; set; }
    public required byte[] DocumentFingerprint { get; set; }
    public DateOnly DocumentExpiresOn { get; set; }
    public DateTimeOffset VerifiedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

internal sealed class KycSessionRow
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public required string Provider { get; init; }
    public string? ProviderSessionId { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

internal sealed class IdentityDocumentClaimRow
{
    public required byte[] DocumentFingerprint { get; init; }
    public Guid UserId { get; init; }
    public DateTimeOffset ClaimedAt { get; init; }
}
