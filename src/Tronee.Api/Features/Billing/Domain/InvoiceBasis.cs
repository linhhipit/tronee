namespace Tronee.Api.Features.Billing.Domain;

internal readonly record struct BillingDays(DateOnly? Start, DateOnly? EndExclusive);

internal enum ServicePricing
{
    PerMonth,
    PerPersonPerMonth,
    MeterReading
}

internal sealed record PropertyServicePrice(string ServiceKey, ServicePricing Method, decimal? UnitPriceVnd);

internal sealed record RentSegment(string LineKey, long? MonthlyRentVnd, BillingDays Days);

internal sealed record InvoiceAdjustment(string LineKey, long? AmountVnd);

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

// Each basis covers one contract and one payer for the supplied billing month.
// Services included in rent come from the verified contract terms for that obligation.
internal sealed record RoomInvoiceBasis(
    string RoomKey,
    IReadOnlyList<RentSegment> Rent,
    IReadOnlyList<ServiceUsage> Services,
    IReadOnlyList<InvoiceAdjustment> Adjustments,
    bool HasSignedPriceConflict = false,
    IReadOnlyList<string>? ServicesIncludedInRent = null);
