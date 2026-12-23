namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class NotificationEmailHost(IServiceScopeFactory services, TimeProvider clock,
    ILogger<NotificationEmailHost> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var business = scope.ServiceProvider.GetRequiredService<NotificationEmailWorker>();
                var verification = scope.ServiceProvider.GetRequiredService<VerificationOutboxWorker>();
                var sentBusiness = await business.ProcessNextAsync(stoppingToken);
                var sentVerification = await verification.ProcessNextAsync(stoppingToken);
                if (!sentBusiness && !sentVerification)
                    await Task.Delay(TimeSpan.FromSeconds(2), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Exception messages from storage or adapters can contain payloads or connection details.
                logger.LogWarning("Outbox processing could not finish. Unfinished email leases remain recoverable.");
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
        }
    }
}

// Development and opt-in Testing transport. The log deliberately omits recipients, links and message bodies.
internal sealed class RedactedEmailSender(NotificationEmailContentFactory content, ILogger<RedactedEmailSender> logger)
    : INotificationEmailSender, IVerificationEmailSender
{
    public Task<NotificationEmailSendOutcome> SendAsync(string verifiedAddress, NotificationEmailJob job, Guid messageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var email = content.ForNotification(job);
        logger.LogInformation("Synthetic business email accepted by the local sink. Kind {NotificationKind}, body length {BodyLength}",
            job.Kind, email.Body.Length);
        return Task.FromResult(NotificationEmailSendOutcome.Accepted);
    }

    public Task<NotificationEmailSendOutcome> SendAsync(string address, string verificationToken, Guid messageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var email = content.ForVerification(verificationToken);
        logger.LogInformation("Synthetic verification email accepted by the local sink. Body length {BodyLength}", email.Body.Length);
        return Task.FromResult(NotificationEmailSendOutcome.Accepted);
    }
}
