using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.UnitTests.Communication;

public sealed class SmtpEmailSenderTests
{
    private const string Recipient = "nguoi.nhan@example.test";
    private const string Token = "Synthetic-Token_0123456789";
    private const string Password = "synthetic-smtp-password";
    private static readonly Guid MessageId = Guid.Parse("0f0e0d0c-0b0a-0908-0706-050403020100");
    private readonly LogCapture logs = new();

    [Fact]
    public async Task Auth01_verification_email_carries_the_link_in_text_and_html()
    {
        await using var server = new FakeSmtpServer();

        Assert.Equal(NotificationEmailSendOutcome.Accepted, await VerifyAsync(Sender(server)));

        var message = Assert.Single(server.Messages).Parse();
        const string link = $"https://fixture.example.invalid/xac-minh-email#token={Token}";
        var from = Assert.IsType<MailboxAddress>(Assert.Single(message.From));
        Assert.Equal(("Tronee", "no-reply@mail.example.test"), (from.Name, from.Address));
        Assert.Equal(Recipient, Assert.IsType<MailboxAddress>(Assert.Single(message.To)).Address);
        Assert.Equal("Xác minh địa chỉ email", message.Subject);
        Assert.Contains("Mở Tronee để xác minh địa chỉ email của bạn.", message.TextBody, StringComparison.Ordinal);
        Assert.Contains(link, message.TextBody, StringComparison.Ordinal);
        Assert.Contains($"href=\"{link}\"", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Mở Tronee để xác minh địa chỉ email của bạn.", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(server.Commands, command => command.Line.StartsWith($"RCPT TO:<{Recipient}>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Notif02_business_email_encodes_html_and_cannot_add_headers()
    {
        await using var server = new FakeSmtpServer();
        var job = new NotificationEmailJob(Guid.NewGuid(), "event", Guid.NewGuid(), NotificationKind.LandlordRejected,
            "Hồ sơ cần bổ sung\r\nBcc: other@example.test", "Lý do: <script>alert(\"1\")</script> & thiếu giấy tờ",
            null, DateTimeOffset.UnixEpoch);

        Assert.Equal(NotificationEmailSendOutcome.Accepted,
            await Sender(server).SendAsync(Recipient, job, MessageId, default));

        var received = Assert.Single(server.Messages);
        var message = received.Parse();
        Assert.Empty(message.Bcc);
        Assert.DoesNotContain("\nBcc:", received.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Hồ sơ cần bổ sung", message.Subject, StringComparison.Ordinal);
        Assert.Contains(job.Body, message.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", message.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("&amp; thiếu giấy tờ", message.HtmlBody, StringComparison.Ordinal);
        Assert.Single(server.Commands, command => command.Line.StartsWith("RCPT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MAIL", "451 later", false)]
    // The sender address is shared configuration, so refusing it must not discard every queued email.
    [InlineData("MAIL", "550 sender refused", false)]
    [InlineData("MAIL", "553 sender refused", false)]
    [InlineData("MAIL", "554 sender refused", false)]
    [InlineData("RCPT", "450 busy", false)]
    [InlineData("RCPT", "550 unknown", true)]
    [InlineData("DATA", "421 closing", false)]
    [InlineData("DATA", "554 refused", true)]
    [InlineData(".", "452 storage", false)]
    [InlineData(".", "550 content refused", true)]
    // The server refused the session before it saw this message. A later attempt can still succeed.
    [InlineData("CONNECT", "421 busy", false)]
    [InlineData("CONNECT", "554 no service", false)]
    public async Task Smtp_replies_decide_between_retry_and_final_failure(string step, string reply, bool permanent)
    {
        await using var server = new FakeSmtpServer { Reply = current => current == step ? reply : null };

        Assert.Equal(permanent ? NotificationEmailSendOutcome.PermanentFailure : NotificationEmailSendOutcome.TransientFailure,
            await VerifyAsync(Sender(server)));
    }

    [Theory]
    [InlineData(false, "530 5.7.0 Authentication required")]
    [InlineData(true, "530 5.7.0 Must issue a STARTTLS command first")]
    public async Task Server_that_requires_login_or_tls_is_retried_and_named_in_the_log(bool offerStartTls, string reply)
    {
        await using var server = new FakeSmtpServer
        {
            OfferStartTls = offerStartTls,
            Reply = step => step == "MAIL" ? reply : null
        };

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure, await VerifyAsync(Sender(server)));

        Assert.Empty(server.Messages);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(MessageId.ToString(), line, StringComparison.Ordinal);
        Assert.Contains("530", line, StringComparison.Ordinal);
        Assert.DoesNotContain("5.7.0", line, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ClientFailures))]
    public async Task Any_client_failure_keeps_the_retry_schedule(string failure)
    {
        Exception error = failure switch
        {
            nameof(ServiceNotConnectedException) => new ServiceNotConnectedException(Recipient),
            nameof(InvalidOperationException) => new InvalidOperationException(Recipient),
            nameof(ObjectDisposedException) => new ObjectDisposedException(Recipient),
            nameof(ArgumentException) => new ArgumentException(Recipient),
            // Raised inside the client while neither the time limit nor shutdown asked for it.
            _ => new TaskCanceledException(Recipient)
        };

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure,
            await VerifyAsync(Sender(1025, createClient: () => new FailingClient(error))));

        var line = Assert.Single(logs.Lines);
        Assert.Contains(MessageId.ToString(), line, StringComparison.Ordinal);
        Assert.Contains(error.GetType().Name, line, StringComparison.Ordinal);
        Assert.DoesNotContain(Recipient, line, StringComparison.Ordinal);
    }

    public static TheoryData<string> ClientFailures => new(nameof(ServiceNotConnectedException),
        nameof(InvalidOperationException), nameof(ObjectDisposedException), nameof(ArgumentException),
        nameof(TaskCanceledException));

    [Fact]
    public async Task Reply_lost_after_data_is_retried_with_the_same_message_id()
    {
        await using var server = new FakeSmtpServer { Reply = step => step == "." ? FakeSmtpServer.Drop : null };
        var sender = Sender(server);

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure, await VerifyAsync(sender));
        server.Reply = _ => null;
        Assert.Equal(NotificationEmailSendOutcome.Accepted, await VerifyAsync(sender));

        // The server holds two copies. The shared Message-ID is what identifies the second one as a repeat.
        Assert.Equal(new[] { "0f0e0d0c0b0a09080706050403020100@mail.example.test", "0f0e0d0c0b0a09080706050403020100@mail.example.test" },
            server.Messages.Select(message => message.Parse().MessageId));
    }

    [Theory]
    [InlineData("CONNECT")]
    [InlineData("EHLO")]
    [InlineData("RCPT")]
    [InlineData("DATA")]
    public async Task Connection_lost_before_the_message_is_retried(string step)
    {
        await using var server = new FakeSmtpServer { Reply = current => current == step ? FakeSmtpServer.Drop : null };

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure, await VerifyAsync(Sender(server)));
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task Unreachable_server_is_retried()
    {
        using var unused = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unused.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure,
            await VerifyAsync(Sender(((IPEndPoint)unused.LocalEndPoint!).Port)));
    }

    [Fact]
    public async Task Slow_goodbye_does_not_turn_an_accepted_email_into_a_retry()
    {
        await using var server = new FakeSmtpServer { Before = HoldAt("QUIT") };
        var elapsed = Stopwatch.StartNew();

        Assert.Equal(NotificationEmailSendOutcome.Accepted, await VerifyAsync(Sender(server)));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Took {elapsed.Elapsed}.");
    }

    [Fact]
    public async Task Silent_server_is_bounded_by_the_delivery_policy()
    {
        await using var server = new FakeSmtpServer { Before = HoldAt("MAIL") };
        var sender = Sender(server);
        var elapsed = Stopwatch.StartNew();

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure, await EmailDeliveryPolicy.SendAsync(
            token => sender.SendAsync(Recipient, Token, MessageId, token), default));
        // The lease lasts two minutes, so the attempt must end well before another worker can claim the row.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(30), $"Took {elapsed.Elapsed}.");
    }

    [Fact]
    public async Task Cancellation_stops_a_send_in_progress()
    {
        using var stopping = new CancellationTokenSource();
        await using var server = new FakeSmtpServer
        {
            Before = async (step, token) =>
            {
                if (step != "MAIL")
                    return;
                await stopping.CancelAsync();
                await Task.Delay(Timeout.Infinite, token);
            }
        };

        var send = Sender(server).SendAsync(Recipient, Token, MessageId, stopping.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(server.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tls_modes_encrypt_credentials_and_message(bool implicitTls)
    {
        var security = implicitTls ? SmtpSecurity.ImplicitTls : SmtpSecurity.StartTls;
        using var authority = new FakeSmtpAuthority();
        await using var server = TlsServer(security, authority.Issue(IPAddress.Loopback));

        Assert.Equal(NotificationEmailSendOutcome.Accepted,
            await VerifyAsync(Sender(server, security, authority.CreateClient, credentials: true)));

        Assert.True(Assert.Single(server.Messages).Encrypted);
        var auth = Assert.Single(server.Commands, command => command.Line.StartsWith("AUTH", StringComparison.Ordinal));
        Assert.True(auth.Encrypted);
        Assert.Equal($"\0fixture-user\0{Password}",
            Encoding.UTF8.GetString(Convert.FromBase64String(auth.Line.Split(' ')[^1])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartTls_never_continues_in_clear_text(bool offeredThenRefused)
    {
        await using var server = new FakeSmtpServer
        {
            OfferStartTls = offeredThenRefused,
            Reply = step => step == "STARTTLS" ? "454 not available" : null
        };

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure,
            await VerifyAsync(Sender(server, SmtpSecurity.StartTls, credentials: true)));

        Assert.Empty(server.Messages);
        Assert.DoesNotContain(server.Commands, command => command.Line.StartsWith("AUTH", StringComparison.Ordinal) ||
            command.Line.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Certificate_problems_stop_delivery(bool implicitTls, bool trustedButWrongName)
    {
        var security = implicitTls ? SmtpSecurity.ImplicitTls : SmtpSecurity.StartTls;
        using var authority = new FakeSmtpAuthority();
        await using var server = TlsServer(security, trustedButWrongName
            ? authority.Issue(dnsName: "other.example.test") : authority.Issue(IPAddress.Loopback));

        // Without a client factory the sender uses its production client, which does not know this authority.
        Assert.Equal(NotificationEmailSendOutcome.TransientFailure, await VerifyAsync(
            Sender(server, security, trustedButWrongName ? authority.CreateClient : null, credentials: true)));

        Assert.Empty(server.Messages);
        Assert.DoesNotContain(server.Commands, command => command.Line.StartsWith("AUTH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rejected_credentials_keep_the_email_for_a_later_attempt()
    {
        using var authority = new FakeSmtpAuthority();
        await using var server = TlsServer(SmtpSecurity.StartTls, authority.Issue(IPAddress.Loopback),
            step => step == "AUTH" ? "535 rejected" : null);

        Assert.Equal(NotificationEmailSendOutcome.TransientFailure,
            await VerifyAsync(Sender(server, SmtpSecurity.StartTls, authority.CreateClient, credentials: true)));
        Assert.Empty(server.Messages);
    }

    [Theory]
    [InlineData("a@example.test, b@example.test")]
    [InlineData("a@example.test\r\nBcc: b@example.test")]
    [InlineData("Name <a@example.test>")]
    [InlineData("not-an-address")]
    public async Task Recipient_must_be_one_bare_address(string address)
    {
        await using var server = new FakeSmtpServer();

        Assert.Equal(NotificationEmailSendOutcome.PermanentFailure,
            await Sender(server).SendAsync(address, Token, MessageId, default));
        Assert.Empty(server.Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("RCPT")]
    [InlineData(".")]
    [InlineData("AUTH")]
    public async Task Logs_name_the_outcome_without_personal_data(string? failingStep)
    {
        using var authority = new FakeSmtpAuthority();
        await using var server = TlsServer(SmtpSecurity.StartTls, authority.Issue(IPAddress.Loopback),
            step => step == failingStep ? $"550 {Recipient} {Token} server-text-canary" : null);

        await VerifyAsync(Sender(server, SmtpSecurity.StartTls, authority.CreateClient, credentials: true));

        var written = string.Join('\n', logs.Lines);
        Assert.Contains(MessageId.ToString(), written, StringComparison.Ordinal);
        foreach (var secret in new[] { Recipient, "nguoi.nhan", Token, "xac-minh-email", "fixture.example.invalid", "Xác minh",
            "fixture-user", Password, "server-text-canary" })
        {
            Assert.DoesNotContain(secret, written, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static Task<NotificationEmailSendOutcome> VerifyAsync(SmtpEmailSender sender) =>
        sender.SendAsync(Recipient, Token, MessageId, default);

    private static Func<string, CancellationToken, Task> HoldAt(string held) =>
        (step, token) => step == held ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;

    private static FakeSmtpServer TlsServer(SmtpSecurity security,
        System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, Func<string, string?>? reply = null) => new()
        {
            Certificate = certificate,
            ImplicitTls = security == SmtpSecurity.ImplicitTls,
            OfferStartTls = security == SmtpSecurity.StartTls,
            Reply = reply ?? (_ => null)
        };

    private SmtpEmailSender Sender(FakeSmtpServer server, SmtpSecurity security = SmtpSecurity.None,
        Func<SmtpClient>? createClient = null, bool credentials = false) =>
        Sender(server.Port, security, createClient, credentials);

    private SmtpEmailSender Sender(int port, SmtpSecurity security = SmtpSecurity.None,
        Func<SmtpClient>? createClient = null, bool credentials = false) =>
        new(new SmtpEmailSettings("127.0.0.1", port, security, "no-reply@mail.example.test",
                credentials ? "fixture-user" : null, credentials ? Password : null),
            new NotificationEmailContentFactory(new Uri("https://fixture.example.invalid")), logs, createClient);

    private sealed class FailingClient(Exception error) : SmtpClient
    {
        public override Task ConnectAsync(string host, int port, SecureSocketOptions options,
            CancellationToken cancellationToken = default) => Task.FromException(error);
    }

    private sealed class LogCapture : ILogger<SmtpEmailSender>
    {
        internal ConcurrentQueue<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(' ', pairs) : "";
            Lines.Enqueue($"{formatter(state, exception)} {values} {exception}");
        }
    }
}
