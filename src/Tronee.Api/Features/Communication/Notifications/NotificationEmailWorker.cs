namespace Tronee.Api.Features.Communication.Notifications;

internal enum NotificationEmailSendOutcome { Accepted, TransientFailure, PermanentFailure }
internal enum NotificationEmailJobOutcome { Sent, Skipped, Failed }

internal sealed record NotificationEmailClaim(NotificationEmailJob Job, Guid LeaseId, int Attempt);
internal sealed record NotificationEmailCompletion(
    DateTimeOffset? RetryAt, NotificationEmailJobOutcome? Outcome, DateTimeOffset? CompletedAt);

// Claim one committed, due job exclusively. Persist the one-based attempt count and use a durable,
// recoverable lease or equivalent row lock. Ignore completions from stale claims.
// Clear payload at terminal completion and retain the replay key.
internal interface INotificationEmailQueue
{
    Task<NotificationEmailClaim?> ClaimDueAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task CompleteAsync(NotificationEmailClaim claim, NotificationEmailCompletion completion,
        CancellationToken cancellationToken);
}

internal interface INotificationEmailRecipients
{
    Task<string?> GetVerifiedAddressAsync(Guid accountId, CancellationToken cancellationToken);
}

// The adapter composes the internal notice link from Job.NoticeId and trusted configuration.
// Use a bounded send and classify known transport failures. Accepted means transport acceptance.
internal interface INotificationEmailSender
{
    Task<NotificationEmailSendOutcome> SendAsync(string verifiedAddress, NotificationEmailJob job,
        CancellationToken cancellationToken);
}

internal sealed class NotificationEmailWorker(
    INotificationEmailQueue queue, INotificationEmailRecipients recipients,
    INotificationEmailSender sender, TimeProvider clock)
{
    private static readonly TimeSpan[] RetryDelays =
            [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    internal async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var claim = await queue.ClaimDueAsync(clock.GetUtcNow(), cancellationToken);
        if (claim is null)
            return false;

        var outcome = await SendAsync(claim, cancellationToken);
        var now = clock.GetUtcNow();
        var completion = outcome is { } terminal
            ? new NotificationEmailCompletion(null, terminal, now)
            : new NotificationEmailCompletion(now + RetryDelays[claim.Attempt - 1], null, null);
        await queue.CompleteAsync(claim, completion, cancellationToken);
        return true;
    }

    private async Task<NotificationEmailJobOutcome?> SendAsync(NotificationEmailClaim claim,
        CancellationToken cancellationToken)
    {
        if (claim.Attempt <= 0 || claim.Attempt > RetryDelays.Length + 1)
            return NotificationEmailJobOutcome.Failed;

        var verifiedAddress = await recipients.GetVerifiedAddressAsync(claim.Job.RecipientAccountId, cancellationToken);
        if (string.IsNullOrWhiteSpace(verifiedAddress))
            return NotificationEmailJobOutcome.Skipped;

        var result = await sender.SendAsync(verifiedAddress, claim.Job, cancellationToken);
        return result switch
        {
            NotificationEmailSendOutcome.Accepted => NotificationEmailJobOutcome.Sent,
            NotificationEmailSendOutcome.TransientFailure when claim.Attempt <= RetryDelays.Length => null,
            _ => NotificationEmailJobOutcome.Failed
        };
    }
}
