using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Notifications;

internal interface IVerificationEmailSender
{
    Task<NotificationEmailSendOutcome> SendAsync(string address, string verificationToken, Guid messageId,
        CancellationToken cancellationToken);
}

internal sealed class VerificationOutboxWorker(
    OutboxEmailLeases leases, TroneeDbContext db, IDataProtectionProvider protection,
    IVerificationEmailSender sender, TimeProvider clock)
{
    private static readonly string[] Types = [VerificationEmailQueue.InitialType, VerificationEmailQueue.ResendType];

    internal async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var row = await leases.ClaimAsync(Types, clock.GetUtcNow(), cancellationToken);
        if (row is null)
            return false;

        var result = await HandleAsync(row, cancellationToken);
        await leases.CompleteAsync(row.Id, row.Attempts,
            EmailDeliveryPolicy.Complete(result, row.Attempts, clock.GetUtcNow()), cancellationToken);
        return true;
    }

    private async Task<NotificationEmailJobOutcome?> HandleAsync(OutboxMessage row, CancellationToken cancellationToken)
    {
        if (!EmailDeliveryPolicy.CanAttempt(row.Attempts))
            return NotificationEmailJobOutcome.Failed;

        var payload = ReadPayload(row.Payload);
        if (row.RecipientUserId is not { } recipient || payload is null)
            return NotificationEmailJobOutcome.Failed;

        var now = clock.GetUtcNow();
        var address = await db.Set<AuthUser>().Where(user => user.Id == recipient &&
            user.VerifiedAt == null && user.VerificationExpiresAt > now && user.VerificationHash == payload.VerificationHash)
            .Select(user => user.Email).SingleOrDefaultAsync(cancellationToken);
        if (address is null)
            return NotificationEmailJobOutcome.Skipped;

        string raw;
        try
        {
            raw = protection.CreateProtector(VerificationEmailQueue.ProtectionPurpose).Unprotect(payload.ProtectedToken);
        }
        catch (CryptographicException)
        {
            return NotificationEmailJobOutcome.Failed;
        }

        if (AuthTokens.Hash(raw) != payload.VerificationHash)
            return NotificationEmailJobOutcome.Failed;

        var result = await EmailDeliveryPolicy.SendAsync(
            token => sender.SendAsync(address, raw, row.Id, token), cancellationToken);
        return EmailDeliveryPolicy.TerminalOutcome(result, row.Attempts);
    }

    private static VerificationEmailPayload? ReadPayload(string? json)
    {
        try
        {
            var payload = json is null ? null : JsonSerializer.Deserialize<VerificationEmailPayload>(json);
            return payload is { VerificationHash.Length: 64, ProtectedToken.Length: > 0 } ? payload : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
