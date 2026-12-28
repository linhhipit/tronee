using System.Collections.Immutable;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Payments.Domain;

internal enum CommissionContractOrigin
{
    External,
    Marketplace,
    LandlordNative
}

internal enum CommissionInvoiceState
{
    Unpaid,
    Paid,
    Cancelled,
    NoPaymentRequired
}

internal enum CommissionLineKind
{
    Rent,
    Service,
    Surcharge,
    Deduction
}

internal sealed record CommissionInvoice(
    Guid InvoiceId,
    long Version,
    Guid LandlordId,
    Guid PropertyId,
    DateOnly InvoiceMonth,
    DateOnly DueDate,
    DateTimeOffset IssuedAt,
    CommissionContractOrigin Origin,
    CommissionInvoiceState State,
    bool IsEffective);

internal sealed record CommissionInvoiceLine(string Key, CommissionLineKind Kind, ExactNumber ExactAmount)
{
    // The ledger compares ordered lines by value. Direct simulations have no issued rent terms.
    internal (DateOnly Start, DateOnly EndExclusive, decimal MonthlyRent)? RentTerms { get; init; }
}

internal enum CommissionRentEvidenceKind
{
    Unverified,
    VerifiedBankTransfer,
    ConfirmedCash
}

internal sealed record CommissionRentEvidence(
    Guid ProofId,
    Guid InvoiceId,
    long InvoiceVersion,
    CommissionRentEvidenceKind Kind,
    DateTimeOffset TransactionAt,
    DateTimeOffset VerifiedAt,
    long AmountVnd);

internal sealed record CommissionPolicy(string Id, DateOnly EffectiveFrom, int RateBasisPoints);

internal readonly record struct CommissionPeriod(Guid LandlordId, DateOnly BillingMonth);

internal enum CommissionRecognitionReason
{
    Current,
    VerifiedAfterClose,
    RecordedAfterClose
}

internal sealed record CommissionContribution(
    CommissionInvoice Invoice,
    ImmutableArray<CommissionInvoiceLine> InvoiceLines,
    CommissionRentEvidence Evidence,
    CommissionPolicy Policy,
    CommissionPeriod Period,
    DateOnly TransactionMonth,
    DateTimeOffset RecordedAt,
    CommissionRecognitionReason Reason,
    bool PaidLate,
    ExactNumber ExactRent,
    ExactNumber ExactFee);

internal enum CommissionRecognitionStatus
{
    Recorded,
    Replay,
    NotEligible,
    Review,
    Retry
}

internal sealed record CommissionRecognitionResult(
    CommissionRecognitionStatus Status, CommissionContribution? Contribution = null);

internal sealed record CommissionClosedLine(CommissionContribution Source, long DisplayFeeVnd);

internal sealed record CommissionClosedPeriod(
    CommissionPeriod Period,
    DateTimeOffset ClosedAt,
    DateTimeOffset? DueAt,
    ExactNumber ExactFee,
    long AmountVnd,
    ImmutableArray<CommissionClosedLine> Lines)
{
    public string Mode => "SIMULATED";

    public string SimulationLabel => "MÔ PHỎNG, KHÔNG PHÁT SINH TIỀN THẬT";
}

internal enum CommissionCloseStatus
{
    NotReady,
    Closed,
    Replay,
    OutOfRange
}

internal sealed record CommissionCloseResult(CommissionCloseStatus Status, CommissionClosedPeriod? Statement = null);

internal enum CommissionFeeStatus
{
    Open,
    NoReceivable,
    Issued,
    Overdue,
    Paid
}

internal enum CommissionFeeEvidenceKind
{
    Unverified,
    ReturnUrl,
    VerifiedTenantRent,
    VerifiedPlatformFee
}

internal sealed record CommissionFeeEvidence(
    Guid ProofId, CommissionPeriod Period, CommissionFeeEvidenceKind Kind, long AmountVnd, DateTimeOffset VerifiedAt);

internal enum CommissionFeeReceiptStatus
{
    Rejected,
    Recorded,
    Replay,
    Conflict
}
