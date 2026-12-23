using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.UnitTests.Communication;

public sealed class NotificationEmailWorkerTests
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly NotificationEmailJob Job = new(Guid.NewGuid(), "test-event", Guid.NewGuid(),
        NotificationKind.ContractReady, "Hợp đồng đã sẵn sàng ký", "Mở Tronee để xem và ký hợp đồng.", Now.AddHours(48), Now);

    [Fact]
    public async Task Notif04_transient_failure_retries_same_job_and_deadline_when_due()
    {
        var clock = new Clock();
        var queue = new QueueFake();
        var sender = new Sender(NotificationEmailSendOutcome.TransientFailure, NotificationEmailSendOutcome.Accepted);
        var worker = new NotificationEmailWorker(queue, new Recipients(), sender, clock);

        Assert.True(await worker.ProcessNextAsync(default));
        var retry = Assert.Single(queue.Completions).RetryAt;
        Assert.True(retry > Now);
        Assert.Null(Assert.Single(queue.Completions).Outcome);
        Assert.False(await worker.ProcessNextAsync(default));

        clock.Now = retry!.Value;
        Assert.True(await worker.ProcessNextAsync(default));
        Assert.Equal(NotificationEmailJobOutcome.Sent, queue.Completions[1].Outcome);
        Assert.Equal(clock.Now, queue.Completions[1].CompletedAt);
        Assert.Equal(new[] { Job, Job }, sender.Sent);
        Assert.Equal(2, queue.Attempts);
    }

    [Fact]
    public async Task Missing_verified_address_is_skipped_without_sending()
    {
        var queue = new QueueFake();
        var sender = new Sender();
        var worker = new NotificationEmailWorker(queue, new Recipients(null), sender, new Clock());

        Assert.True(await worker.ProcessNextAsync(default));
        Assert.Equal(NotificationEmailJobOutcome.Skipped, Assert.Single(queue.Completions).Outcome);
        Assert.Empty(sender.Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Permanent_failure_or_exhausted_attempts_finishes_job(bool permanent)
    {
        var queue = new QueueFake { Attempts = permanent ? 0 : 3 };
        var sender = new Sender(permanent ? NotificationEmailSendOutcome.PermanentFailure
            : NotificationEmailSendOutcome.TransientFailure);
        var worker = new NotificationEmailWorker(queue, new Recipients(), sender, new Clock());

        Assert.True(await worker.ProcessNextAsync(default));
        var completion = Assert.Single(queue.Completions);
        Assert.Equal(NotificationEmailJobOutcome.Failed, completion.Outcome);
        Assert.Null(completion.RetryAt);
        Assert.Equal(Now, completion.CompletedAt);
    }

    [Fact]
    public void VerificationLinkUsesConfiguredOriginAndKeepsTokenInFragment()
    {
        var factory = new NotificationEmailContentFactory(
            NotificationEmailContentFactory.ParseOrigin("https://fixture.example.invalid"));
        const string synthetic = "verification+fixture";
        var content = factory.ForVerification(synthetic);

        Assert.Equal("https://fixture.example.invalid/xac-minh-email", content.Link.GetLeftPart(UriPartial.Path));
        Assert.Equal("#token=verification%2Bfixture", content.Link.Fragment);
        Assert.Empty(content.Link.Query);
        Assert.DoesNotContain(synthetic, content.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(synthetic, content.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void SigningEmailNamesTheCommonDeadlineAndUsesTheInternalContractRoute()
    {
        var factory = new NotificationEmailContentFactory(
            NotificationEmailContentFactory.ParseOrigin("https://fixture.example.invalid"));
        var contractId = Guid.NewGuid();
        var content = factory.ForNotification(Job with { TargetId = contractId });

        Assert.Equal($"/hop-dong/{contractId:D}", content.Link.AbsolutePath);
        Assert.Contains("19:00 03/06/2030", content.Body, StringComparison.Ordinal);
        Assert.Empty(content.Link.Query);
    }

    private sealed class QueueFake : INotificationEmailQueue
    {
        internal int Attempts { get; set; }
        internal List<NotificationEmailCompletion> Completions { get; } = [];

        public Task<NotificationEmailClaim?> ClaimDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var last = Completions.LastOrDefault();
            return Task.FromResult(last?.Outcome is not null || last?.RetryAt > now
                ? null : new NotificationEmailClaim(Job, Guid.NewGuid(), ++Attempts));
        }

        public Task CompleteAsync(NotificationEmailClaim claim, NotificationEmailCompletion completion,
            CancellationToken cancellationToken)
        {
            Completions.Add(completion);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = NotificationEmailWorkerTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Recipients(string? address = "recipient@example.test") : INotificationEmailRecipients
    {
        public Task<string?> GetVerifiedAddressAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(address);
    }

    private sealed class Sender(params NotificationEmailSendOutcome[] outcomes) : INotificationEmailSender
    {
        internal List<NotificationEmailJob> Sent { get; } = [];

        public Task<NotificationEmailSendOutcome> SendAsync(string address, NotificationEmailJob job, Guid messageId,
            CancellationToken cancellationToken)
        {
            Assert.Equal("recipient@example.test", address);
            Sent.Add(job);
            return Task.FromResult(outcomes[Sent.Count - 1]);
        }
    }
}
