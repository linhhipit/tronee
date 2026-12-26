namespace Tronee.Api.Features.Billing.Domain;

internal enum InvoiceCalculationState
{
    Empty,
    Incomplete,
    PriceConflict,
    InvalidTotal,
    Ready,
    ZeroValid
}

internal enum InvoiceIssueCode
{
    Empty,
    MissingServicePrices,
    MissingRequiredData,
    InvalidConfiguration,
    PriceConflict,
    InvalidPeriod,
    OverlappingRent,
    InvalidOccupantCount,
    InvalidMeterReading,
    InvalidAdjustment,
    InvalidLineKey,
    DuplicateLineKey,
    NegativeTotal,
    OutOfRange,
    OverlappingServiceUsage,
    InvalidDescription
}

internal enum InvoiceLineKind
{
    Rent,
    Service,
    Adjustment
}

internal sealed record InvoiceIssue(InvoiceIssueCode Code, string? LineKey = null);

internal sealed record CalculatedInvoiceLine(
    string LineKey, InvoiceLineKind Kind, decimal UnitPriceVnd, ExactNumber Quantity, ExactNumber ExactAmount, long DisplayVnd);

internal sealed record InvoiceCalculationResult(
    InvoiceCalculationState State,
    ExactNumber? ExactTotal,
    long? TotalVnd,
    IReadOnlyList<CalculatedInvoiceLine> Lines,
    IReadOnlyList<InvoiceIssue> Issues)
{
    public string CalculationVersion => "FINAL_V1";
    public bool CalculationAllowsIssuance => State is InvoiceCalculationState.Ready or InvoiceCalculationState.ZeroValid;
    public bool PaymentRequired => State == InvoiceCalculationState.Ready;
}

internal sealed record RoomInvoiceResult(string RoomKey, InvoiceCalculationResult Invoice);
