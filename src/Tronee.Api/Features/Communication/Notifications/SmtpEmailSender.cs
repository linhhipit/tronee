using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using MailKit;
using MailKit.Net.Smtp;
using MimeKit;

namespace Tronee.Api.Features.Communication.Notifications;

// Delivery is at least once. When the connection breaks after the server took the message but before its reply
// arrives, the attempt counts as transient and the next one sends the same Message-ID again.
internal sealed class SmtpEmailSender(SmtpEmailSettings settings, NotificationEmailContentFactory content,
    ILogger<SmtpEmailSender> logger, Func<SmtpClient>? createClient = null)
    : INotificationEmailSender, IVerificationEmailSender
{
    private static readonly HtmlEncoder Html = HtmlEncoder.Create(UnicodeRanges.All);

    public Task<NotificationEmailSendOutcome> SendAsync(string verifiedAddress, NotificationEmailJob job, Guid messageId,
        CancellationToken cancellationToken) =>
        DeliverAsync(verifiedAddress, content.ForNotification(job), messageId, cancellationToken);

    public Task<NotificationEmailSendOutcome> SendAsync(string address, string verificationToken, Guid messageId,
        CancellationToken cancellationToken) =>
        DeliverAsync(address, content.ForVerification(verificationToken), messageId, cancellationToken);

    private async Task<NotificationEmailSendOutcome> DeliverAsync(string address, NotificationEmailContent email,
        Guid messageId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SmtpEmailSettings.TryParseAddress(address, out var recipient))
        {
            logger.LogWarning("Email {MessageId} has an unusable recipient address and was not sent", messageId);
            return NotificationEmailSendOutcome.PermanentFailure;
        }

        using var message = Compose(recipient, email, messageId);
        // The client verifies the server certificate and its revocation status by default.
        var client = createClient?.Invoke() ?? new SmtpClient();
        var submitting = false;
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, settings.SocketOptions, cancellationToken);
            if (settings.Username is { } username)
            {
                await client.AuthenticateAsync(Encoding.UTF8, new NetworkCredential(username, settings.Password),
                    cancellationToken);
            }

            submitting = true;
            await client.SendAsync(FormatOptions.Default, new SendRequest(message), cancellationToken);
            logger.LogInformation("SMTP server accepted email {MessageId}", messageId);
            return NotificationEmailSendOutcome.Accepted;
        }
        // MailKit reports failures through unrelated types, some derived from InvalidOperationException. Any of them
        // must return an outcome, or the outbox row waits for its lease instead of the retry schedule.
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var (reply, command) = error switch
            {
                SmtpCommandException refused => (refused.StatusCode, refused.Command),
                SmtpServiceNotAuthenticatedException refused => (refused.StatusCode, refused.Command),
                _ => ((SmtpStatusCode?)null, (SmtpCommand?)null)
            };
            // A 5xx reply is final only for this recipient or this message. Before that it describes the session,
            // the login or the shared sender address, which an operator can repair while the email waits.
            var permanent = submitting && error is SmtpCommandException && command != SmtpCommand.MailFrom &&
                (int?)reply >= 500;
            // Exception and reply texts can repeat the recipient, so only the type and the code are logged.
            logger.LogWarning("Email {MessageId} was not accepted. Submitting {Submitting}, failure {Failure}, " +
                "SMTP code {SmtpCode}, permanent {Permanent}", messageId, submitting, error.GetType().Name, (int?)reply, permanent);
            return permanent ? NotificationEmailSendOutcome.PermanentFailure : NotificationEmailSendOutcome.TransientFailure;
        }
        finally
        {
            // The outcome is already known. Waiting for QUIT could exceed the send limit and repeat an accepted email.
            _ = CloseAsync(client);
        }
    }

    private MimeMessage Compose(MailboxAddress recipient, NotificationEmailContent email, Guid messageId)
    {
        var from = new MailboxAddress(SmtpEmailSettings.FromName, settings.FromAddress);
        var message = new MimeMessage
        {
            MessageId = $"{messageId:N}@{from.Domain}",
            Subject = string.Concat(email.Title.Select(character => char.IsControl(character) ? ' ' : character))
        };
        message.From.Add(from);
        message.To.Add(recipient);

        var link = Html.Encode(email.Link.AbsoluteUri);
        message.Body = new BodyBuilder
        {
            TextBody = $"{email.Body}\n\n{email.Link.AbsoluteUri}\n",
            HtmlBody = $"""
                <!doctype html>
                <html lang="vi">
                <body>
                <p>{Html.Encode(email.Body)}</p>
                <p><a href="{link}">Mở Tronee</a></p>
                <p>Nếu không bấm được, hãy sao chép liên kết này vào trình duyệt: {link}</p>
                </body>
                </html>
                """
        }.ToMessageBody();
        return message;
    }

    private static async Task CloseAsync(SmtpClient client)
    {
        using (client)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                if (client.IsConnected)
                    await client.DisconnectAsync(true, limit.Token);
            }
            catch (Exception)
            {
                // Disposing the client closes the socket. The delivery outcome does not depend on this step.
            }
        }
    }
}
