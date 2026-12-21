using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class RentalNotificationTargets(RentalRequestService rental, INotificationTargetAccess otherTargets)
    : INotificationTargetAccess
{
    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace? workspace, CancellationToken cancellationToken)
    {
        var rentalWorkspace = kind switch
        {
            NotificationKind.RentalRequested => RentalWorkspace.Landlord,
            NotificationKind.RentalResult or NotificationKind.DepositDue or NotificationKind.DepositReconciled =>
                (RentalWorkspace?)RentalWorkspace.Tenant,
            _ => null
        };
        if (rentalWorkspace is not { } selected)
            return await otherTargets.CheckAsync(accountId, kind, hint, workspace, cancellationToken);

        var allowed = await rental.CanOpenNotificationTargetAsync(hint.Id, accountId, selected, cancellationToken);
        return allowed ? new(NotificationTargetStatus.Available, selected == RentalWorkspace.Landlord
            ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant) : new(NotificationTargetStatus.Forbidden, null);
    }
}
