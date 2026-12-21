using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class OutboxEmailLeases(TroneeDbContext db)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    internal async Task<OutboxMessage?> ClaimAsync(string[] types, DateTimeOffset now, CancellationToken token)
    {
        // The claim is one committed statement. NextAttemptAt doubles as the lease deadline.
        // Attempts fences a late completion after the same message has been claimed again.
        var rows = await db.Set<OutboxMessage>().FromSqlInterpolated($"""
            WITH candidate AS (
                SELECT "Id"
                FROM "OutboxMessages"
                WHERE "CompletedAt" IS NULL AND "NextAttemptAt" <= {now} AND "Type" = ANY ({types})
                ORDER BY "NextAttemptAt", "Id"
                LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE "OutboxMessages" AS message
            SET "Attempts" = message."Attempts" + 1, "NextAttemptAt" = {now + LeaseDuration}
            FROM candidate
            WHERE message."Id" = candidate."Id"
            RETURNING message.*
            """).AsNoTracking().ToListAsync(token);
        return rows.SingleOrDefault();
    }

    internal async Task CompleteAsync(Guid id, int attempt, NotificationEmailCompletion completion,
        CancellationToken token)
    {
        var row = db.Set<OutboxMessage>()
            .Where(message => message.Id == id && message.Attempts == attempt && message.CompletedAt == null);
        if (completion is { RetryAt: { } retryAt, Outcome: null, CompletedAt: null })
        {
            await row.ExecuteUpdateAsync(update => update.SetProperty(message => message.NextAttemptAt, retryAt), token);
        }
        else if (completion is { RetryAt: null, Outcome: { } outcome, CompletedAt: { } completedAt })
        {
            await row.ExecuteUpdateAsync(update => update
                .SetProperty(message => message.CompletedAt, completedAt)
                .SetProperty(message => message.Outcome, outcome.ToString())
                .SetProperty(message => message.Payload, (string?)null), token);
        }
        else
        {
            throw new ArgumentException("An outbox completion requires either a retry or a terminal result.",
                nameof(completion));
        }
    }
}

internal sealed class NotificationEmailQueue(OutboxEmailLeases leases) : INotificationEmailQueue
{
    internal const string Contract = "ContractSigningReadyEmail";
    internal const string Appendix = "AppendixSigningReadyEmail";
    internal const string LandlordRegistration = "LandlordRegistrationResultEmail";
    private static readonly string[] Types = [Contract, Appendix, LandlordRegistration];

    public async Task<NotificationEmailClaim?> ClaimDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = await leases.ClaimAsync(Types, now, cancellationToken);
        if (row is null)
            return null;

        if (ReadPayload(row) is { } job)
            return new NotificationEmailClaim(job, row.Id, row.Attempts);

        await leases.CompleteAsync(row.Id, row.Attempts,
            new NotificationEmailCompletion(null, NotificationEmailJobOutcome.Failed, now), cancellationToken);
        return null;
    }

    public Task CompleteAsync(NotificationEmailClaim claim, NotificationEmailCompletion completion,
        CancellationToken cancellationToken) => leases.CompleteAsync(claim.LeaseId, claim.Attempt, completion,
            cancellationToken);

    private static NotificationEmailJob? ReadPayload(OutboxMessage row)
    {
        try
        {
            var job = row.Payload is { } json ? JsonSerializer.Deserialize<NotificationEmailJob>(json) : null;
            if (job is null || job.NoticeId == Guid.Empty || job.RecipientAccountId == Guid.Empty ||
                job.RecipientAccountId != row.RecipientUserId || job.SourceKey != row.DeduplicationKey)
            {
                return null;
            }

            return row.Type switch
            {
                Contract when job.Kind == NotificationKind.ContractReady && job.SigningDeadline > job.CreatedAt => job,
                Appendix when job.Kind == NotificationKind.AppendixReady => job,
                LandlordRegistration when job.Kind is NotificationKind.LandlordApproved or NotificationKind.LandlordRejected => job,
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed class NotificationEmailRecipients(TroneeDbContext db) : INotificationEmailRecipients
{
    public Task<string?> GetVerifiedAddressAsync(Guid accountId, CancellationToken cancellationToken) =>
        db.Set<AuthUser>().Where(user => user.Id == accountId && user.VerifiedAt != null)
            .Select(user => (string?)user.Email).SingleOrDefaultAsync(cancellationToken);
}
