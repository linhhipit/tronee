using System.Security.Claims;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.UnitTests.Communication;

public sealed class NotificationInboxTests
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly Guid OtherAccount = Guid.NewGuid();
    private static readonly Notification Notice = NewNotice(Account, NotificationWorkspace.Landlord);

    [Fact]
    public async Task D57147_all_includes_account_notices_and_workspace_filters_keep_account_totals()
    {
        var store = new InboxStore(Notice, NewNotice(Account, NotificationWorkspace.Tenant),
            NewNotice(Account, null), NewNotice(OtherAccount, NotificationWorkspace.Tenant));
        var inbox = new NotificationInbox(store, new AccessFake(), new Clock());
        var all = await inbox.ReadAsync(Account, null, null, 25, default);
        var tenant = await inbox.ReadAsync(Account, NotificationWorkspace.Tenant, null, 25, default);
        var landlord = await inbox.ReadAsync(Account, NotificationWorkspace.Landlord, null, 25, default);

        Assert.Equal(3, all.Items.Count);
        Assert.Equal(new NotificationUnreadCounts(3, 1, 1), all.Unread);
        Assert.Equal(all.Unread, tenant.Unread);
        Assert.Equal(all.Unread, landlord.Unread);
        Assert.Equal(NotificationWorkspace.Tenant, Assert.Single(tenant.Items).Workspace);
        Assert.Equal(Notice.Id, Assert.Single(landlord.Items).Id);
    }

    [Theory]
    [InlineData("Expired")]
    [InlineData("Deleted")]
    [InlineData("Unavailable")]
    [InlineData("Forbidden")]
    public async Task Notif03_denied_destinations_keep_approved_history_without_hint_or_read(string statusName)
    {
        var status = Enum.Parse<NotificationTargetStatus>(statusName);
        var store = new InboxStore(Notice);
        var inbox = new NotificationInbox(store, new AccessFake { Status = status }, new Clock());
        var destination = await inbox.ResolveAsync(Principal(Account), Notice.Id, default);

        Assert.Equal(new NotificationDestination(status), destination);
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, Notice.TargetHint, default));
        var page = await inbox.ReadAsync(Account, null, null, 20, default);
        var item = Assert.Single(page.Items);
        Assert.Equal(Notice.Title, item.Title);
        Assert.Equal(Notice.Body, item.Body);
        Assert.Null(item.ReadAt);
        Assert.Equal(1, page.Unread.All);
    }

    [Fact]
    public async Task Confirm_checks_fresh_authority_and_matching_target_then_preserves_first_read()
    {
        var store = new InboxStore(Notice);
        var access = new AccessFake();
        var clock = new Clock();
        var inbox = new NotificationInbox(store, access, clock);

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Available, Notice.TargetHint,
            NotificationWorkspace.Landlord), await inbox.ResolveAsync(Principal(Account), Notice.Id, default));
        Assert.Null(store.Items[0].ReadAt);
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, null, default));
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, Notice.TargetHint with { Id = Guid.NewGuid() }, default));

        access.Status = NotificationTargetStatus.Forbidden;
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, Notice.TargetHint, default));
        access.Status = NotificationTargetStatus.Available;
        Assert.Equal(Now, await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, Notice.TargetHint, default));
        clock.Now = Now.AddMinutes(1);
        Assert.Equal(Now, await inbox.ConfirmOpenedAsync(Principal(Account), Notice.Id, Notice.TargetHint, default));
        Assert.Equal(new NotificationUnreadCounts(0, 0, 0), (await inbox.ReadAsync(Account, null, null, 20, default)).Unread);
    }

    [Fact]
    public async Task Other_accounts_cannot_resolve_or_acknowledge_a_notice()
    {
        var access = new AccessFake();
        var inbox = new NotificationInbox(new InboxStore(Notice), access, new Clock());

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Unavailable),
            await inbox.ResolveAsync(Principal(OtherAccount), Notice.Id, default));
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(OtherAccount), Notice.Id, Notice.TargetHint, default));
        Assert.Equal(0, access.Calls);
    }

    [Fact]
    public async Task Unmapped_target_never_reaches_the_authority_adapter()
    {
        var notice = Notice with { TargetHint = new NotificationTargetHint("https://example.test", Notice.TargetHint.Id) };
        var access = new AccessFake();
        var inbox = new NotificationInbox(new InboxStore(notice), access, new Clock());

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Unavailable),
            await inbox.ResolveAsync(Principal(Account), notice.Id, default));
        Assert.Null(await inbox.ConfirmOpenedAsync(Principal(Account), notice.Id, notice.TargetHint, default));
        Assert.Equal(0, access.Calls);
    }

    [Fact]
    public async Task Missing_workspace_capability_denies_resolve_and_confirm_without_calling_target_source()
    {
        var store = new InboxStore(Notice);
        var access = new AccessFake();
        var inbox = new NotificationInbox(store, access, new Clock());
        var tenant = Principal(Account, AuthRoles.Tenant);

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Forbidden),
            await inbox.ResolveAsync(tenant, Notice.Id, default));
        Assert.Equal((NotificationTargetStatus.Forbidden, (DateTimeOffset?)null),
            await inbox.ConfirmDestinationOpenedAsync(tenant, Notice.Id, Notice.TargetHint, default));
        Assert.Equal(0, access.Calls);
        Assert.Null(store.Items[0].ReadAt);
    }

    [Fact]
    public async Task Missing_workspace_capability_still_returns_forbidden_when_target_source_throws()
    {
        var store = new InboxStore(Notice);
        var access = new AccessFake { Error = new InvalidOperationException("Target store unavailable.") };
        var inbox = new NotificationInbox(store, access, new Clock());
        var tenant = Principal(Account, AuthRoles.Tenant);

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Forbidden),
            await inbox.ResolveAsync(tenant, Notice.Id, default));
        Assert.Equal((NotificationTargetStatus.Forbidden, (DateTimeOffset?)null),
            await inbox.ConfirmDestinationOpenedAsync(tenant, Notice.Id, Notice.TargetHint, default));
        Assert.Equal(0, access.Calls);
        Assert.Null(store.Items[0].ReadAt);
    }

    [Fact]
    public async Task Target_workspace_override_still_rechecks_principal_capability()
    {
        var tenantNotice = NewNotice(Account, NotificationWorkspace.Tenant);
        var store = new InboxStore(tenantNotice);
        var access = new AccessFake();
        var inbox = new NotificationInbox(store, access, new Clock());
        var tenant = Principal(Account, AuthRoles.Tenant);

        Assert.Equal(new NotificationDestination(NotificationTargetStatus.Forbidden),
            await inbox.ResolveAsync(tenant, tenantNotice.Id, default));
        Assert.Equal((NotificationTargetStatus.Forbidden, (DateTimeOffset?)null),
            await inbox.ConfirmDestinationOpenedAsync(tenant, tenantNotice.Id, tenantNotice.TargetHint, default));
        Assert.Equal(2, access.Calls);
        Assert.Null(store.Items[0].ReadAt);
    }

    private static ClaimsPrincipal Principal(Guid id, string role = AuthRoles.Landlord) =>
        IdentityAccess.CreatePrincipal(id, Guid.NewGuid(), role, false, []);

    private static Notification NewNotice(Guid account, NotificationWorkspace? workspace) => new(
        Guid.NewGuid(), "test-event", account, workspace, NotificationKind.ContractReady,
        NotificationContext.Contract, new NotificationTargetHint("contract", Guid.NewGuid()),
        "Hợp đồng đã sẵn sàng ký", "Mở Tronee để xem và ký hợp đồng.", Now.AddHours(-1));

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = NotificationInboxTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AccessFake : INotificationTargetAccess
    {
        internal NotificationTargetStatus Status { get; set; } = NotificationTargetStatus.Available;
        internal Exception? Error { get; set; }
        internal int Calls { get; private set; }

        public Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
            NotificationWorkspace? workspace, CancellationToken cancellationToken)
        {
            Calls++;
            if (Error is not null)
                throw Error;

            return Task.FromResult(new NotificationTargetAccess(Status, NotificationWorkspace.Landlord));
        }
    }

    private sealed class InboxStore(params Notification[] items) : INotificationInboxStore
    {
        internal Notification[] Items { get; } = items;

        public Task<NotificationPage> ReadAsync(Guid accountId, NotificationWorkspace? workspace,
            NotificationCursor? after, int pageSize, CancellationToken cancellationToken)
        {
            var owned = Items.Where(item => item.RecipientAccountId == accountId).ToArray();
            var unread = owned.Where(item => item.ReadAt is null).ToArray();
            return Task.FromResult(new NotificationPage(
                owned.Where(item => workspace is null || item.Workspace == workspace).ToArray(),
                new NotificationUnreadCounts(unread.Length,
                    unread.Count(item => item.Workspace == NotificationWorkspace.Tenant),
                    unread.Count(item => item.Workspace == NotificationWorkspace.Landlord)), null));
        }

        public Task<Notification?> FindAsync(Guid accountId, Guid noticeId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.SingleOrDefault(item => item.RecipientAccountId == accountId && item.Id == noticeId));

        public Task<DateTimeOffset?> MarkReadAsync(Guid accountId, Guid noticeId, DateTimeOffset openedAt,
            CancellationToken cancellationToken)
        {
            var index = Array.FindIndex(Items, item => item.RecipientAccountId == accountId && item.Id == noticeId);
            if (index < 0)
                return Task.FromResult<DateTimeOffset?>(null);

            Items[index] = Items[index] with { ReadAt = Items[index].ReadAt ?? openedAt };
            return Task.FromResult(Items[index].ReadAt);
        }
    }
}
