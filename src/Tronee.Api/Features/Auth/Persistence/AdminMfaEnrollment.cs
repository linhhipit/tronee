namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class AdminMfaEnrollment
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Disabled = "Disabled";

    public Guid AdminUserId { get; init; }
    public required string Method { get; set; }
    public required string Status { get; set; }
    public string? CredentialRef { get; set; }

    /// <summary>The newest accepted time step. A code from this step or an older one is rejected.</summary>
    public long? LastAcceptedStep { get; set; }

    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
}
