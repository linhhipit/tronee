using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

internal static class AuthTokens
{
    public static string New() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string? Hash(string? value) =>
        value is { Length: 43 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value)))
            : null;
}

internal sealed class VerificationEmailQueue(TroneeDbContext db, IDataProtectionProvider protection)
{
    public const string InitialType = "VerificationEmail";
    public const string ResendType = "VerificationEmailResend";
    public const string ProtectionPurpose = "Tronee.Identity.VerificationEmail.v1";

    public void Enqueue(AuthUser user, DateTimeOffset now, bool resend)
    {
        var raw = AuthTokens.New();
        var hash = AuthTokens.Hash(raw)!;
        var id = Guid.NewGuid();
        user.VerificationHash = hash;
        user.VerificationExpiresAt = now.AddHours(24);
        user.LastVerificationSentAt = now;

        db.Set<OutboxMessage>().Add(new OutboxMessage
        {
            Id = id,
            Type = resend ? ResendType : InitialType,
            RecipientUserId = user.Id,
            Payload = JsonSerializer.Serialize(new VerificationEmailPayload(
                hash, protection.CreateProtector(ProtectionPurpose).Protect(raw))),
            DeduplicationKey = id.ToString("N"),
            CreatedAt = now,
            NextAttemptAt = now
        });
    }
}

internal sealed record VerificationEmailPayload(string VerificationHash, string ProtectedToken);
