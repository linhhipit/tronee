using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed record NotificationEmailJob(
    Guid NoticeId, string SourceKey, Guid RecipientAccountId, NotificationKind Kind,
    string Title, string Body, DateTimeOffset? SigningDeadline, DateTimeOffset CreatedAt, Guid? TargetId = null);

// Bound to the business writer's transaction. Stage the notice and optional job atomically,
// without committing. The writer rolls back its whole transaction on failure.
// A concurrent replay of (SourceKey, RecipientAccountId) is a no-op.
// Keep the deduplication key while the source event can replay, even after payload cleanup.
internal interface INotificationTransaction
{
    Task StageOnceAsync(Notification notice, OutboxMessage? email, CancellationToken cancellationToken);
}

internal sealed class NotificationPublisher(INotificationTransaction transaction)
{
    // For producers that do not yet have an intent or domain record to map.
    internal async Task PublishAsync(NotificationEvent source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var policy = NotificationPolicy.For(source.Kind);
        if (source.EventId == Guid.Empty || source.TargetId == Guid.Empty || source.OccurredAt == default)
            throw new ArgumentException("An event, target and occurrence time are required.", nameof(source));

        NotificationPolicy.RequireUnmappedProducer(source.Kind);
        if (source.Parties.Any(party => party.AccountId == Guid.Empty ||
            !Enum.IsDefined(party.Role) || !Enum.IsDefined(party.Workspace)))
        {
            throw new ArgumentException("Invalid notification party.", nameof(source));
        }

        var recipients = source.Parties.Where(party => NotificationPolicy.Includes(source.Kind, party.Role))
            .GroupBy(party => party.AccountId)
            .OrderBy(recipient => recipient.Key)
            .ToArray();
        if (policy.Email && recipients.Length == 0)
            throw new ArgumentException("The business email requires a recipient from the source record.", nameof(source));

        foreach (var recipient in recipients)
        {
            await StageAsync($"event:{source.EventId:N}", source.Kind, source.TargetId, recipient.Key,
                NotificationPolicy.Workspace(source.Kind, recipient), source.OccurredAt, null, cancellationToken);
        }
    }

    internal Task StageAsync(string sourceKey, NotificationKind kind, Guid targetId, Guid accountId,
        NotificationWorkspace? workspace, DateTimeOffset occurredAt, DateTimeOffset? deadline, CancellationToken token,
        (string Title, string Body)? text = null)
    {
        if (string.IsNullOrWhiteSpace(sourceKey) || sourceKey.Length > 255 ||
            targetId == Guid.Empty || accountId == Guid.Empty || occurredAt == default)
        {
            throw new ArgumentException("A valid source key, target, recipient and occurrence time are required.");
        }

        var policy = NotificationPolicy.For(kind);
        var (title, body) = text ?? (policy.Title, policy.Body);
        if (kind is NotificationKind.ContractReady or NotificationKind.ContractSigningRecovered)
        {
            if (deadline is not { } signingDeadline || signingDeadline <= occurredAt)
                throw new ArgumentException("The future signing deadline for this session is required.", nameof(deadline));

            if (kind == NotificationKind.ContractSigningRecovered)
            {
                var vietnamTime = signingDeadline.ToOffset(TimeSpan.FromHours(7));
                body = FormattableString.Invariant($"{body} {vietnamTime:HH:mm dd/MM/yyyy} (giờ Việt Nam).");
            }
        }

        var notice = new Notification(NoticeId(sourceKey, accountId), sourceKey, accountId, workspace, kind, policy.Context,
            new(policy.TargetType, targetId), title, body, occurredAt);
        return transaction.StageOnceAsync(notice, policy.Email ? CreateOutboxMessage(notice, deadline) : null, token);
    }

    internal static Guid NoticeId(string sourceKey, Guid accountId)
    {
        var input = Encoding.UTF8.GetBytes($"tronee:notification:v1/{accountId:N}/{sourceKey}");
        var hash = SHA256.HashData(input);
        // RFC 9562 custom UUID. Keep byte order and namespace fixed for replay.
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private static OutboxMessage CreateOutboxMessage(Notification notice, DateTimeOffset? deadline)
    {
        var type = notice.Kind switch
        {
            NotificationKind.ContractReady => NotificationEmailQueue.Contract,
            NotificationKind.AppendixReady => NotificationEmailQueue.Appendix,
            NotificationKind.LandlordApproved or NotificationKind.LandlordRejected => NotificationEmailQueue.LandlordRegistration,
            _ => throw new ArgumentOutOfRangeException(nameof(notice))
        };
        return new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = type,
            RecipientUserId = notice.RecipientAccountId,
            DeduplicationKey = notice.SourceKey,
            CreatedAt = notice.CreatedAt,
            NextAttemptAt = notice.CreatedAt,
            Payload = JsonSerializer.Serialize(new NotificationEmailJob(notice.Id, notice.SourceKey,
                notice.RecipientAccountId, notice.Kind, notice.Title, notice.Body, deadline, notice.CreatedAt, notice.TargetHint.Id))
        };
    }
}
