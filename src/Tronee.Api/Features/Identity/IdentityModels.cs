namespace Tronee.Api.Features.Identity;

internal sealed class RegisterRequest
{
    public string? Email { get; init; }
    public string? Password { get; init; }
    public string? DisplayName { get; init; }
}

internal sealed class PasswordLoginRequest
{
    public string? Email { get; init; }
    public string? Password { get; init; }
}

internal sealed record ResendVerificationRequest(string? Email);

internal sealed class VerifyEmailRequest
{
    public string? Token { get; init; }
}

internal sealed class LogoutRequest
{
    public string? SessionId { get; init; }
}

internal sealed record LogoutResult(LogoutDecision Decision, bool ClearCookie);

internal enum LogoutDecision
{
    Completed,
    Superseded,
    Unverified
}

internal sealed class AccessTokenResponse
{
    public required string AccessToken { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed record AccountProfile(Guid Id, string Email, string DisplayName, string Role, DateTimeOffset VerifiedAt);

internal enum LoginStatus
{
    InvalidCredentials,
    EmailVerificationRequired,
    Succeeded
}

internal sealed class SessionIssue
{
    public required Guid UserId { get; init; }
    public required Guid SessionId { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed record LoginResult(LoginStatus Status, SessionIssue? Session = null);
