namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class ExternalLogin
{
    public Guid UserId { get; init; }
    public required string Provider { get; init; }
    public required string ProviderSubject { get; init; }
}
