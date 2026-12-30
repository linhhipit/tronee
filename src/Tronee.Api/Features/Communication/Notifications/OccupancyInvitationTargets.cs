using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class OccupancyInvitationTargets(IEnumerable<OccupancyInvitations> invitations) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType is "occupancy-invitation" or "occupancy";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        if (workspace != NotificationWorkspace.Tenant || invitations.SingleOrDefault() is not { } source)
            return new(NotificationTargetStatus.Unavailable, null);

        if (kind == NotificationKind.OccupantChanged && hint.Type == "occupancy")
            return await source.StayAsync(accountId, hint.Id, cancellationToken) is null
                ? new(NotificationTargetStatus.Unavailable, null)
                : new(NotificationTargetStatus.Available, workspace);

        if (kind != NotificationKind.OccupantInvited || hint.Type != "occupancy-invitation")
            return new(NotificationTargetStatus.Unavailable, null);

        var (view, expired) = await source.FindAsync(accountId, hint.Id, cancellationToken);
        if (expired)
            return new(NotificationTargetStatus.Expired, workspace);

        return view is null
            ? new(NotificationTargetStatus.Unavailable, null)
            : new(NotificationTargetStatus.Available, workspace);
    }
}
