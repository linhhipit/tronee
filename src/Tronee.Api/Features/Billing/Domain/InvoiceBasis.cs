namespace Tronee.Api.Features.Billing.Domain;

internal readonly record struct BillingDays(DateOnly? Start, DateOnly? EndExclusive);

internal enum ServicePricing
{
    PerMonth,
    PerPersonPerMonth,
    MeterReading
}

internal sealed record PropertyServicePrice(string ServiceKey, ServicePricing Method, decimal? UnitPriceVnd);

internal sealed record RentSegment(string LineKey, decimal? MonthlyRentVnd, BillingDays Days);

internal sealed record InvoiceAdjustment(string LineKey, decimal? AmountVnd);

// Historical readings are marked only by the caller that has verified the stored evidence.
internal sealed record MeterReading(string Raw, bool IsVerifiedHistorical = false)
{
    private const int MaxIntegerDigits = 15;
    private const int MaxFractionDigits = 6;

    public bool TryGetDigits(out ReadOnlySpan<char> whole, out ReadOnlySpan<char> fraction)
    {
        whole = default;
        fraction = default;
        var text = Raw.AsSpan();
        if (!IsVerifiedHistorical && text.Length > MaxIntegerDigits + 1 + MaxFractionDigits)
            return false;

        var point = text.IndexOf('.');
        whole = point < 0 ? text : text[..point];
        fraction = point < 0 ? ReadOnlySpan<char>.Empty : text[(point + 1)..];

        if (!IsVerifiedHistorical && (whole.Length > MaxIntegerDigits || fraction.Length > MaxFractionDigits))
            return false;

        if (whole.IsEmpty || whole.ContainsAnyExceptInRange('0', '9') || (whole[0] == '0' && whole.Length > 1))
            return false;

        return point < 0 || (!fraction.IsEmpty && !fraction.ContainsAnyExceptInRange('0', '9'));
    }
}

internal sealed record ServiceUsage(
    string ServiceKey,
    string LineKey,
    BillingDays Days,
    int? Occupants = null,
    MeterReading? StartReading = null,
    MeterReading? EndReading = null);

// The caller verifies the effective contract terms and room capacity for this interval.
// RoomCapacity is null when the rental target has no applicable room capacity.
internal sealed record VerifiedOccupancySegment(
    DateOnly Start, DateOnly EndExclusive, int ContractOccupantCount, int? RoomCapacity);

// Each basis covers one contract and one payer for the supplied billing month.
// Services included in rent come from the verified contract terms for that obligation.
// When no occupancy projection is supplied, the caller has already verified the usage counts.
internal sealed record RoomInvoiceBasis(
    string RoomKey,
    IReadOnlyList<RentSegment> Rent,
    IReadOnlyList<ServiceUsage> Services,
    IReadOnlyList<InvoiceAdjustment> Adjustments,
    bool HasSignedPriceConflict = false,
    IReadOnlyList<string>? ServicesIncludedInRent = null,
    IReadOnlyList<VerifiedOccupancySegment>? OccupancySegments = null);

internal static class InvoiceMoney
{
    private const decimal MaxNumeric14Point2 = 999_999_999_999.99m;

    public const long MaxStoredWholeVnd = (long)MaxNumeric14Point2;
    public const long MaxWireWholeVnd = 999_999_999_999_999;

    public static InvoiceIssueCode? ValidateInput(decimal? amount, bool isAdjustment = false)
    {
        if (amount is not { } value)
            return InvoiceIssueCode.MissingRequiredData;
        if (value is < -MaxNumeric14Point2 or > MaxNumeric14Point2)
            return InvoiceIssueCode.OutOfRange;
        if (value == 0 || value % 0.01m != 0 || (!isAdjustment && value < 0))
            return isAdjustment ? InvoiceIssueCode.InvalidAdjustment : InvoiceIssueCode.InvalidConfiguration;

        return null;
    }
}
