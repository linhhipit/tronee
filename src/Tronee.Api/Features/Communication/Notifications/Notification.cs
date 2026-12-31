namespace Tronee.Api.Features.Communication.Notifications;

internal enum NotificationWorkspace { Tenant, Landlord }

internal enum NotificationKind
{
    ContractReady, AppendixReady, LandlordApproved, LandlordRejected, PropertyReview,
    RentalRequested, RentalResult, DepositDue, DepositReconciled, InvoiceIssued,
    InvoiceCancelled, PaymentResult, HandoverChanged, DepositProposed, DepositSettled,
    OccupantInvited, OccupantChanged, ViewingChanged, SupportStatusChanged,
    ContractAttention, ContractCompleted, ContractSigningExpired, AppendixApplied, DepositProcessing,
    ContractSigningRecovered, DepositObjected,
    EarlyEndProposed, EarlyEndConfirmed, EarlyEndAgreed, EarlyEndDeclined
}

internal enum NotificationContext
{
    Contract, Appendix, LandlordRegistration, Property, RentalRequest, Deposit,
    Invoice, Payment, Handover, Occupancy, Viewing, Support
}

internal enum NotificationPartyRole
{
    Applicant, Landlord, DepositObligor, DepositBeneficiary, InvitedOccupant, AffectedOccupant, SupportRequester
}

// Only write-owning features supply these facts from their authoritative records.
internal sealed record NotificationParty(Guid AccountId, NotificationPartyRole Role, NotificationWorkspace Workspace);

internal sealed record NotificationEvent(
    Guid EventId, NotificationKind Kind, Guid TargetId, DateTimeOffset OccurredAt,
    IReadOnlyCollection<NotificationParty> Parties);

internal sealed record NotificationTargetHint(string Type, Guid Id,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ProposalId = null);

internal sealed record Notification(
    Guid Id, string SourceKey, Guid RecipientAccountId, NotificationWorkspace? Workspace,
    NotificationKind Kind, NotificationContext Context, NotificationTargetHint TargetHint,
    string Title, string Body, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt = null);
