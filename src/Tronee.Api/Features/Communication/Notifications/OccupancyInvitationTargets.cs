using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class OccupancyInvitationTargets(IEnumerable<OccupancyInvitations> invitations) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType == "occupancy-invitation";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        if (kind != NotificationKind.OccupantInvited || workspace != NotificationWorkspace.Tenant ||
            !Handles(hint.Type) || invitations.SingleOrDefault() is not { } source)
            return new(NotificationTargetStatus.Unavailable, null);

        var (view, expired) = await source.FindAsync(accountId, hint.Id, cancellationToken);
        if (expired)
            return new(NotificationTargetStatus.Expired, workspace);

        return view is null
            ? new(NotificationTargetStatus.Unavailable, null)
            : new(NotificationTargetStatus.Available, workspace);
    }
}
