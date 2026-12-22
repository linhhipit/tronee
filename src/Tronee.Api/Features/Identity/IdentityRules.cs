using System.Net.Mail;

namespace Tronee.Api.Features.Identity;

internal static class IdentityRules
{
    public static bool TryNormalizeEmail(string? input, out string email, out string normalized)
    {
        var trimmed = input?.Trim();
        if (trimmed is { Length: > 0 and <= 254 } &&
            trimmed.All(character => char.IsAscii(character) && !char.IsControl(character)) &&
            MailAddress.TryCreate(trimmed, out var address) &&
            string.Equals(address.Address, trimmed, StringComparison.Ordinal))
        {
            email = trimmed;
            normalized = email.ToUpperInvariant();
            return true;
        }

        email = normalized = "";
        return false;
    }

    public static bool IsRegistrationPassword(string? password) => password is { Length: >= 15 and <= 128 };

    public static bool IsLoginPassword(string? password) => password is { Length: > 0 and <= 128 };
}

internal enum RefreshDecision
{
    Reject,
    Rotate,
    Revoke
}

internal static class SessionRules
{
    public static bool IsActive(DateTimeOffset expiresAt, DateTimeOffset? revokedAt, DateTimeOffset now) =>
        revokedAt is null && expiresAt > now;

    public static RefreshDecision Refresh(
        DateTimeOffset expiresAt, DateTimeOffset? revokedAt, DateTimeOffset? usedAt, DateTimeOffset now)
    {
        if (!IsActive(expiresAt, revokedAt, now))
        {
            return RefreshDecision.Reject;
        }

        return usedAt is null ? RefreshDecision.Rotate : RefreshDecision.Revoke;
    }

    // The refresh cookie or a valid bearer token proves ownership of the target session.
    public static LogoutDecision EvaluateLogout(Guid targetSessionId, bool targetActive, Guid? cookieSessionId,
        Guid? bearerSessionId)
    {
        if (!targetActive || cookieSessionId == targetSessionId || bearerSessionId == targetSessionId)
        {
            return LogoutDecision.Completed;
        }

        return cookieSessionId is null ? LogoutDecision.Unverified : LogoutDecision.Superseded;
    }
}
