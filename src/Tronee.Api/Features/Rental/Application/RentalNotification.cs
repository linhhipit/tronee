namespace Tronee.Api.Features.Rental.Application;

internal enum RentalWorkspace { Tenant, Landlord }
internal enum RentalNotificationPartyRole { Landlord, Requester, DepositObligor }
internal enum RentalNotificationKind { RentalRequested, RentalWithdrawn, RentalResult, DepositDue, DepositReconciled }
internal enum RentalNotificationEvent
{
    Requested, Accepted, Rejected, DepositDue, DepositVerifying, DepositHeld, DepositExpired, DepositException,
    // The start date passed while the request was still pending, and the applicant withdrew an accepted request.
    Expired, Withdrawn
}

internal readonly record struct RentalNotificationKey(Guid TargetId, RentalNotificationEvent Event, Guid? TransactionId = null);

internal sealed record RentalNotification(
    RentalNotificationKey SourceKey, RentalNotificationKind Kind, Guid RecipientAccountId,
    RentalWorkspace Workspace, DateTimeOffset OccurredAt, DateTimeOffset? PaymentDeadlineAt = null)
{
    public RentalNotificationPartyRole RecipientRole => Kind switch
    {
        RentalNotificationKind.RentalRequested or RentalNotificationKind.RentalWithdrawn => RentalNotificationPartyRole.Landlord,
        RentalNotificationKind.RentalResult => RentalNotificationPartyRole.Requester,
        RentalNotificationKind.DepositDue or RentalNotificationKind.DepositReconciled => RentalNotificationPartyRole.DepositObligor,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };
}
