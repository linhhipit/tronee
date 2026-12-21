namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class AdminMfaEnrollment
{
    public const string Active = "Active";

    public Guid AdminUserId { get; init; }
    public required string Method { get; init; }
    public required string Status { get; set; }
    public string? CredentialRef { get; init; }
}
