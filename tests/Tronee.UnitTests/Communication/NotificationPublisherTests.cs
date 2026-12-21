using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Communication;

public sealed class NotificationPublisherTests
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Landlord = Guid.NewGuid();
    private static readonly Guid Occupant = Guid.NewGuid();

    [Fact]
    public async Task Notif01_replay_stages_one_notice_and_one_email_per_signer_with_original_deadline()
    {
        var transaction = new TransactionFake();
        var publisher = new BusinessNotificationPublisher(new(transaction));
        var deadline = Now.AddHours(48);
        var source = new SigningReady(Guid.NewGuid(), Guid.NewGuid(), Tenant, Landlord, deadline, false);

        await publisher.PublishAsync(source, Now, default);
        await publisher.PublishAsync(source with { Deadline = deadline.AddHours(1) }, Now, default);

        Assert.Equal(2, transaction.Pending.Count);
        foreach (var (notice, email) in transaction.Pending.Values)
        {
            Assert.NotNull(email);
            Assert.Equal("ContractSigningReadyEmail", email.Type);
            Assert.Equal(notice.SourceKey, email.DeduplicationKey);
            Assert.Equal(notice.RecipientAccountId, email.RecipientUserId);
            var payload = JsonSerializer.Deserialize<NotificationEmailJob>(Assert.IsType<string>(email.Payload));
            Assert.NotNull(payload);
            Assert.Equal(notice.Id, payload.NoticeId);
            Assert.Equal(notice.SourceKey, payload.SourceKey);
            Assert.Equal(deadline, payload.SigningDeadline);
            Assert.Equal(new NotificationTargetHint("contract", source.RentalRequestId), notice.TargetHint);
        }

        Assert.Equal(NotificationWorkspace.Tenant,
            Assert.Single(transaction.Pending.Values, item => item.Notice.RecipientAccountId == Tenant).Notice.Workspace);
        Assert.Equal(NotificationWorkspace.Landlord,
            Assert.Single(transaction.Pending.Values, item => item.Notice.RecipientAccountId == Landlord).Notice.Workspace);
    }

    [Fact]
    public async Task Notif05_replay_keeps_notice_identity_across_publisher_instances()
    {
        var first = new TransactionFake();
        var replay = new TransactionFake();
        var source = new SigningReady(Guid.NewGuid(), Guid.NewGuid(), Tenant, Landlord, Now.AddHours(48), false);

        await new BusinessNotificationPublisher(new(first)).PublishAsync(source, Now, default);
        await new BusinessNotificationPublisher(new(replay)).PublishAsync(source, Now, default);

        foreach (var (key, published) in first.Pending)
            Assert.Equal(published.Notice.Id, replay.Pending[key].Notice.Id);
        Assert.Equal(2, first.Pending.Values.Select(item => item.Notice.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("LandlordApproved", "landlord-registration", true, "Tenant")]
    [InlineData("LandlordRejected", "landlord-registration", true, "Tenant")]
    [InlineData("PropertyReview", "property", false, "Landlord")]
    [InlineData("SupportStatusChanged", "support-case", false, "Tenant")]
    public async Task Notif02_and_support_use_approved_channels_and_context(
        string kindName, string targetType, bool emailExpected, string workspace)
    {
        var kind = Enum.Parse<NotificationKind>(kindName);
        var role = kind switch
        {
            NotificationKind.PropertyReview => NotificationPartyRole.Landlord,
            NotificationKind.SupportStatusChanged => NotificationPartyRole.SupportRequester,
            _ => NotificationPartyRole.Applicant
        };
        var transaction = new TransactionFake();
        await new NotificationPublisher(transaction).PublishAsync(Event(kind, Party(Tenant, role)), default);
        var (notice, email) = Assert.Single(transaction.Pending.Values);

        Assert.Equal(targetType, notice.TargetHint.Type);
        Assert.Equal(emailExpected, email is not null);
        Assert.Equal(Enum.Parse<NotificationWorkspace>(workspace), notice.Workspace);
        Assert.False(string.IsNullOrWhiteSpace(notice.Body));
    }

    [Theory]
    [InlineData("DepositProposed", "DepositBeneficiary", 1)]
    [InlineData("DepositSettled", "DepositBeneficiary", 1)]
    [InlineData("OccupantInvited", "InvitedOccupant", 1)]
    [InlineData("OccupantChanged", "AffectedOccupant", 1)]
    public async Task Q15_chooses_authoritative_parties_and_deduplicates_webhook_replay(
        string kindName, string roleName, int expectedCount)
    {
        var kind = Enum.Parse<NotificationKind>(kindName);
        var role = Enum.Parse<NotificationPartyRole>(roleName);
        var transaction = new TransactionFake();
        var publisher = new NotificationPublisher(transaction);
        var source = Event(kind, Party(Tenant, role), Party(Occupant, NotificationPartyRole.Applicant),
            Party(Occupant, role == NotificationPartyRole.AffectedOccupant
                ? NotificationPartyRole.InvitedOccupant : NotificationPartyRole.AffectedOccupant),
            Party(Landlord, NotificationPartyRole.Landlord));

        await publisher.PublishAsync(source, default);
        await publisher.PublishAsync(source, default);

        Assert.Equal(expectedCount, transaction.Pending.Count);
        Assert.Contains(($"event:{source.EventId:N}", Tenant), transaction.Pending.Keys);
        Assert.DoesNotContain(($"event:{source.EventId:N}", Occupant), transaction.Pending.Keys);
        Assert.All(transaction.Pending.Values, item => Assert.Null(item.Email));
    }

    [Fact]
    public async Task Occupant_who_is_also_the_deposit_obligor_is_eligible()
    {
        var transaction = new TransactionFake();
        await new NotificationPublisher(transaction).PublishAsync(Event(NotificationKind.DepositProposed,
            Party(Occupant, NotificationPartyRole.AffectedOccupant), Party(Occupant, NotificationPartyRole.DepositObligor)), default);

        Assert.Equal(Occupant, Assert.Single(transaction.Pending.Values).Notice.RecipientAccountId);
    }

    [Fact]
    public async Task Contract_job_requires_a_deadline_before_staging()
    {
        var transaction = new TransactionFake();
        var publisher = new BusinessNotificationPublisher(new(transaction));
        await Assert.ThrowsAsync<ArgumentException>(() => publisher.PublishAsync(
            new SigningReady(Guid.NewGuid(), Guid.NewGuid(), Tenant, Landlord, Now, false), Now, default));

        Assert.Empty(transaction.Pending);
    }

    [Fact]
    public async Task A_merged_issuer_cannot_bypass_its_typed_adapter()
    {
        var transaction = new TransactionFake();
        var source = Event(NotificationKind.RentalRequested, Party(Landlord, NotificationPartyRole.Landlord));

        await Assert.ThrowsAsync<ArgumentException>(() => new NotificationPublisher(transaction).PublishAsync(source, default));
        Assert.Empty(transaction.Pending);
    }

    private static NotificationEvent Event(NotificationKind kind, params NotificationParty[] parties) =>
        new(Guid.NewGuid(), kind, Guid.NewGuid(), Now, parties);

    private static NotificationParty Party(Guid accountId, NotificationPartyRole role) =>
        new(accountId, role, accountId == Landlord ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant);

    private sealed class TransactionFake : INotificationTransaction
    {
        internal Dictionary<(string, Guid), (Notification Notice, OutboxMessage? Email)> Pending { get; } = [];

        public Task StageOnceAsync(Notification notice, OutboxMessage? email, CancellationToken cancellationToken)
        {
            Pending.TryAdd((notice.SourceKey, notice.RecipientAccountId), (notice, email));
            return Task.CompletedTask;
        }
    }
}
