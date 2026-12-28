namespace Tronee.Api.Features.Payments.Domain;

internal readonly record struct SimulatedInvoiceVersion(Guid Id, long Version);

internal enum SimulatedInvoiceStatus
{
    Draft,
    Incomplete,
    NoPaymentRequired,
    Unpaid,
    Cancelled
}

internal sealed record SimulatedRentInvoice(
    SimulatedInvoiceVersion Key,
    Guid LandlordId,
    SimulatedInvoiceStatus Status,
    long? FinalVnd,
    int ValidLineCount,
    DateTimeOffset EffectiveAt,
    SimulatedTransferDestination? Destination,
    Guid BillToUserId = default);

internal sealed record SimulatedTransferDestination(Guid LandlordId, Guid ConnectionId, Guid AccountId, string Reference);

internal enum SimulatedTransferDirection
{
    Unknown,
    Incoming,
    Outgoing
}

internal readonly record struct SimulatedTransferKey(Guid ConnectionId, string TransactionId);

// OccurredAt represents the bank-attested transaction instant in this fixture.
internal sealed record SimulatedTransfer(
    string Id,
    SimulatedTransferDestination Destination,
    long Amount,
    string Currency,
    SimulatedTransferDirection Direction,
    DateTimeOffset OccurredAt)
{
    public SimulatedTransferKey Key => new(Destination.ConnectionId, Id);
}

// Invoice attribution is a trusted synthetic reconciliation fact supplied separately from source verification.
internal sealed record SimulatedTransferObservation(
    string EventId,
    SimulatedInvoiceVersion Invoice,
    SimulatedTransfer Transfer,
    DateTimeOffset VerifiedAt,
    bool IsSourceVerified,
    bool HasVerifiedInvoiceAttribution = false);

internal readonly record struct SimulatedCashActor(Guid Id, bool MayConfirmCash);

internal sealed record SimulatedCashConfirmation(Guid RequestId, SimulatedInvoiceVersion Invoice, long ReceivedVnd);

internal enum SimulatedPaymentMethod
{
    Cash,
    Transfer
}

internal enum SimulatedPaymentStatus
{
    Recognized,
    Rejected,
    ReviewRequired,
    Excluded
}

internal enum SimulatedPaymentReason
{
    None,
    InvalidInput,
    UnverifiedSource,
    InvoiceUnknown,
    InvoiceVersionMismatch,
    InvoiceNotPayable,
    NoPaymentRequired,
    IncompleteInvoice,
    UnauthorizedCashConfirmation,
    TransferNotConfigured,
    PendingReconciliation,
    TransferTargetMismatch,
    TransferDirectionMismatch,
    CurrencyMismatch,
    AmountMismatch,
    PaymentTimeInvalid,
    EventConflict,
    TransactionConflict,
    TransactionInvoiceConflict,
    CashRequestConflict,
    TransferAfterCash,
    AdditionalTransfer,
    CashAfterTransfer,
    AdditionalCashConfirmation
}

internal sealed record SimulatedRentReceipt(
    SimulatedInvoiceVersion Invoice,
    SimulatedPaymentMethod Method,
    long AmountVnd,
    DateTimeOffset PaidAt,
    DateTimeOffset VerifiedAt,
    string? TransactionId,
    Guid? CashConfirmedBy,
    Guid? ConnectionId = null,
    Guid? CashRequestId = null,
    Guid ProofId = default)
{
    public override string ToString() => nameof(SimulatedRentReceipt);

    public string Currency => "VND";
    public string Mode => RentPaymentSimulator.Mode;
    public string SimulationLabel => RentPaymentSimulator.SimulationLabel;
}

internal enum SimulatedTransferExclusionReason
{
    ReturnedToPayer = 1
}

internal sealed record SimulatedTransferExclusion(SimulatedTransferExclusionReason Reason, DateTimeOffset ReconciledAt);

internal sealed record SimulatedPaymentResult(
    SimulatedPaymentStatus Status,
    SimulatedPaymentReason Reason,
    SimulatedRentReceipt? Receipt = null,
    SimulatedTransferObservation? Observation = null,
    bool IsReplay = false,
    SimulatedTransferExclusion? Exclusion = null)
{
    public string Mode => RentPaymentSimulator.Mode;
    public string SimulationLabel => RentPaymentSimulator.SimulationLabel;
    public bool NewlyRecognized => Status == SimulatedPaymentStatus.Recognized && !IsReplay;
}
