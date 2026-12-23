namespace Tronee.Api.Features.Communication.Notifications;

internal enum NotificationEmailSendOutcome { Accepted, TransientFailure, PermanentFailure }
internal enum NotificationEmailJobOutcome { Sent, Skipped, Failed }

// LeaseId identifies the durable row. Attempt is the fencing token for that row.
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
// MessageId is the outbox row, so every attempt for one job carries the same identity.
internal interface INotificationEmailSender
{
    Task<NotificationEmailSendOutcome> SendAsync(string verifiedAddress, NotificationEmailJob job, Guid messageId,
        CancellationToken cancellationToken);
}

internal static class EmailDeliveryPolicy
{
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    internal static bool CanAttempt(int attempt) => attempt > 0 && attempt <= RetryDelays.Length + 1;

    internal static async Task<NotificationEmailSendOutcome> SendAsync(
        Func<CancellationToken, Task<NotificationEmailSendOutcome>> send, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await send(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return NotificationEmailSendOutcome.TransientFailure;
        }
    }

    internal static NotificationEmailJobOutcome? TerminalOutcome(NotificationEmailSendOutcome result, int attempt) =>
        result switch
        {
            NotificationEmailSendOutcome.Accepted => NotificationEmailJobOutcome.Sent,
            NotificationEmailSendOutcome.TransientFailure when attempt <= RetryDelays.Length => null,
            _ => NotificationEmailJobOutcome.Failed
        };

    internal static NotificationEmailCompletion Complete(
        NotificationEmailJobOutcome? result, int attempt, DateTimeOffset now) =>
        result is { } terminal
            ? new NotificationEmailCompletion(null, terminal, now)
            : new NotificationEmailCompletion(now + RetryDelays[attempt - 1], null, null);
}

internal sealed class NotificationEmailWorker(
    INotificationEmailQueue queue, INotificationEmailRecipients recipients,
    INotificationEmailSender sender, TimeProvider clock)
{
    internal async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var claim = await queue.ClaimDueAsync(clock.GetUtcNow(), cancellationToken);
        if (claim is null)
            return false;

        var outcome = await SendAsync(claim, cancellationToken);
        await queue.CompleteAsync(claim,
            EmailDeliveryPolicy.Complete(outcome, claim.Attempt, clock.GetUtcNow()), cancellationToken);
        return true;
    }

    private async Task<NotificationEmailJobOutcome?> SendAsync(NotificationEmailClaim claim,
        CancellationToken cancellationToken)
    {
        if (!EmailDeliveryPolicy.CanAttempt(claim.Attempt))
            return NotificationEmailJobOutcome.Failed;

        var verifiedAddress = await recipients.GetVerifiedAddressAsync(claim.Job.RecipientAccountId, cancellationToken);
        if (string.IsNullOrWhiteSpace(verifiedAddress))
            return NotificationEmailJobOutcome.Skipped;

        var result = await EmailDeliveryPolicy.SendAsync(
            token => sender.SendAsync(verifiedAddress, claim.Job, claim.LeaseId, token), cancellationToken);
        return EmailDeliveryPolicy.TerminalOutcome(result, claim.Attempt);
    }
}
