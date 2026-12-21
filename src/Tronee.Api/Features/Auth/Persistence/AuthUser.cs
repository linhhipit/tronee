namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class AuthUser
{
    public Guid Id { get; init; }
    public required string Email { get; init; }
    public required string NormalizedEmail { get; init; }
    public required string DisplayName { get; init; }
    public string? PasswordHash { get; set; }
    public string Role { get; set; } = AuthRoles.Tenant;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public string? VerificationHash { get; set; }
    public DateTimeOffset? VerificationExpiresAt { get; set; }
    public DateTimeOffset? LastVerificationSentAt { get; set; }
}

internal static class AuthRoles
{
    public const string Tenant = "Tenant";
    public const string Landlord = "Landlord";
    public const string Admin = "Admin";
}
