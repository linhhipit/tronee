namespace Tronee.Api.Features.Rental.Application;

internal enum RentalWorkspace { Tenant, Landlord }
internal enum RentalNotificationPartyRole { Landlord, Requester, DepositObligor }
internal enum RentalNotificationKind { RentalRequested, RentalResult, DepositDue, DepositReconciled }
internal enum RentalNotificationEvent { Requested, Accepted, Rejected, DepositDue, DepositVerifying, DepositHeld, DepositExpired, DepositException }

internal readonly record struct RentalNotificationKey(Guid TargetId, RentalNotificationEvent Event, Guid? TransactionId = null);

internal sealed record RentalNotification(
    RentalNotificationKey SourceKey, RentalNotificationKind Kind, Guid RecipientAccountId,
    RentalWorkspace Workspace, DateTimeOffset OccurredAt, DateTimeOffset? PaymentDeadlineAt = null)
{
    public RentalNotificationPartyRole RecipientRole => Kind switch
    {
        RentalNotificationKind.RentalRequested => RentalNotificationPartyRole.Landlord,
        RentalNotificationKind.RentalResult => RentalNotificationPartyRole.Requester,
        RentalNotificationKind.DepositDue or RentalNotificationKind.DepositReconciled => RentalNotificationPartyRole.DepositObligor,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };
}
