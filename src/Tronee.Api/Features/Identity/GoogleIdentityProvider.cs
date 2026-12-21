namespace Tronee.Api.Features.Identity;

// A future adapter returns only claims from a validated Google credential.
// Account lookup uses Subject. An email collision requires existing sign-in and explicit linking.
internal interface IGoogleIdentityProvider
{
    Task<VerifiedGoogleIdentity?> VerifyAsync(string credential, CancellationToken cancellationToken);
}

internal sealed record VerifiedGoogleIdentity(string Subject, string Email, bool EmailVerified, string? HostedDomain);
