namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class AdminPermissionGrant
{
    public Guid Id { get; init; }
    public Guid AdminUserId { get; init; }
    public required string Permission { get; init; }
    public required string ScopeType { get; init; }
    public Guid? ScopeId { get; init; }
    public DateTimeOffset GrantedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
}
