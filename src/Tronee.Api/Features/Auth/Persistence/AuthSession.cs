namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class AuthSession
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? AdminMfaVerifiedAt { get; set; }
}

internal sealed class RefreshCredential
{
    public required string Hash { get; init; }
    public Guid SessionId { get; init; }
    public DateTimeOffset? UsedAt { get; set; }
}
