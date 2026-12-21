using System.Security.Claims;
using Tronee.Api.Features.Identity;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed record NotificationUnreadCounts(int All, int Tenant, int Landlord);
internal readonly record struct NotificationCursor(DateTimeOffset CreatedAt, Guid Id);

internal sealed record NotificationPage(
    IReadOnlyList<Notification> Items, NotificationUnreadCounts Unread, NotificationCursor? Next);

// All methods filter by recipient. ReadAsync orders by CreatedAt DESC, Id DESC and
// returns account-wide counts regardless of the page/filter. MarkReadAsync sets ReadAt
// once atomically and returns the existing value on replay, or null if the record is gone.
internal interface INotificationInboxStore
{
    Task<NotificationPage> ReadAsync(Guid accountId, NotificationWorkspace? workspace,
        NotificationCursor? after, int pageSize, CancellationToken cancellationToken);
    Task<Notification?> FindAsync(Guid accountId, Guid noticeId, CancellationToken cancellationToken);
    Task<DateTimeOffset?> MarkReadAsync(Guid accountId, Guid noticeId, DateTimeOffset openedAt,
        CancellationToken cancellationToken);
}

internal enum NotificationTargetStatus { Available, Expired, Deleted, Unavailable, Forbidden }

internal sealed record NotificationTargetAccess(NotificationTargetStatus Status, NotificationWorkspace? Workspace);

// Read-only check against current target and workspace permissions. Return Deleted only
// when it is safe to disclose deletion to this account. Never return private target content.
internal interface INotificationTargetAccess
{
    Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace? workspace, CancellationToken cancellationToken);
}

internal sealed record NotificationInboxItem(
    Guid Id, NotificationWorkspace? Workspace, NotificationKind Kind, NotificationContext Context,
    string Title, string Body, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

internal sealed record NotificationInboxPage(
    IReadOnlyList<NotificationInboxItem> Items, NotificationUnreadCounts Unread, NotificationCursor? Next);

internal sealed record NotificationDestination(
    NotificationTargetStatus Status, NotificationTargetHint? Hint = null, NotificationWorkspace? Workspace = null);

internal sealed class NotificationInbox(
    INotificationInboxStore store, INotificationTargetAccess access, TimeProvider clock)
{
    internal async Task<NotificationInboxPage> ReadAsync(Guid accountId, NotificationWorkspace? workspace,
        NotificationCursor? after, int pageSize, CancellationToken cancellationToken)
    {
        if (accountId == Guid.Empty)
            throw new ArgumentException("An authenticated account is required.", nameof(accountId));

        if (workspace is { } selected && !Enum.IsDefined(selected))
            throw new ArgumentOutOfRangeException(nameof(workspace));

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100);
        var page = await store.ReadAsync(accountId, workspace, after, pageSize, cancellationToken);
        var items = page.Items.Select(item => new NotificationInboxItem(item.Id, item.Workspace, item.Kind,
            item.Context, item.Title, item.Body, item.CreatedAt, item.ReadAt)).ToArray();
        return new NotificationInboxPage(items, page.Unread, page.Next);
    }

    // The caller passes the current authenticated Identity principal from this request.
    internal async Task<NotificationDestination> ResolveAsync(ClaimsPrincipal actor, Guid noticeId,
        CancellationToken cancellationToken)
    {
        var notice = await FindAsync(AccountId(actor), noticeId, cancellationToken);
        return notice is null
            ? new NotificationDestination(NotificationTargetStatus.Unavailable)
            : await ResolveTargetAsync(actor, notice, cancellationToken);
    }

    internal async Task<DateTimeOffset?> ConfirmOpenedAsync(ClaimsPrincipal actor, Guid noticeId,
        NotificationTargetHint? openedTarget, CancellationToken cancellationToken) =>
        (await ConfirmDestinationOpenedAsync(actor, noticeId, openedTarget, cancellationToken)).ReadAt;

    internal async Task<(NotificationTargetStatus Status, DateTimeOffset? ReadAt)> ConfirmDestinationOpenedAsync(
        ClaimsPrincipal actor, Guid noticeId, NotificationTargetHint? openedTarget, CancellationToken cancellationToken)
    {
        if (openedTarget is null)
            return (NotificationTargetStatus.Unavailable, null);

        var accountId = AccountId(actor);
        var notice = await FindAsync(accountId, noticeId, cancellationToken);
        if (notice is null || notice.TargetHint != openedTarget)
            return (NotificationTargetStatus.Unavailable, null);

        var destination = await ResolveTargetAsync(actor, notice, cancellationToken);
        if (destination is not { Status: NotificationTargetStatus.Available, Workspace: not null })
            return (destination.Status, null);

        var now = clock.GetUtcNow();
        if (now < notice.CreatedAt)
            return (NotificationTargetStatus.Unavailable, null);

        var readAt = await store.MarkReadAsync(accountId, noticeId, now, cancellationToken);
        return readAt is null ? (NotificationTargetStatus.Unavailable, null) : (destination.Status, readAt);
    }

    private async Task<Notification?> FindAsync(Guid accountId, Guid noticeId, CancellationToken cancellationToken)
    {
        if (accountId == Guid.Empty || noticeId == Guid.Empty)
            return null;

        var notice = await store.FindAsync(accountId, noticeId, cancellationToken);
        return notice?.RecipientAccountId == accountId && notice.Id == noticeId ? notice : null;
    }

    private async Task<NotificationDestination> ResolveTargetAsync(ClaimsPrincipal actor, Notification notice,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(notice.Kind) || notice.TargetHint.Id == Guid.Empty ||
            notice.TargetHint.Type != NotificationPolicy.For(notice.Kind).TargetType)
        {
            return new NotificationDestination(NotificationTargetStatus.Unavailable);
        }

        var allowed = IdentityAccess.Project(actor).AllowedWorkspaces;
        if (!AllowsWorkspace(allowed, notice.Workspace))
        {
            return new NotificationDestination(NotificationTargetStatus.Forbidden);
        }

        var target = await access.CheckAsync(notice.RecipientAccountId, notice.Kind, notice.TargetHint, notice.Workspace,
            cancellationToken);
        var workspace = target.Workspace ?? notice.Workspace;
        if (workspace != notice.Workspace && !AllowsWorkspace(allowed, workspace))
        {
            return new NotificationDestination(NotificationTargetStatus.Forbidden);
        }

        return target.Status switch
        {
            NotificationTargetStatus.Available when workspace is not null =>
                new NotificationDestination(target.Status, notice.TargetHint, workspace),
            NotificationTargetStatus.Expired or NotificationTargetStatus.Deleted or NotificationTargetStatus.Forbidden =>
                new NotificationDestination(target.Status),
            _ => new NotificationDestination(NotificationTargetStatus.Unavailable)
        };
    }

    private static bool AllowsWorkspace(IReadOnlyList<string> allowed, NotificationWorkspace? workspace) =>
        workspace is null || allowed.Contains(workspace switch
        {
            NotificationWorkspace.Tenant => "tenant",
            NotificationWorkspace.Landlord => "landlord",
            _ => string.Empty
        }, StringComparer.Ordinal);

    private static Guid AccountId(ClaimsPrincipal actor) =>
        actor.Identity?.IsAuthenticated == true &&
        Guid.TryParse(actor.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId) ? accountId : Guid.Empty;
}
