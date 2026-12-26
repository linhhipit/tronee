using System.Globalization;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Billing.Domain;

internal enum InvoiceItemType { Rent, Service, Surcharge, Deduction }

/// <summary>Readings entered by the landlord for one metered service.</summary>
internal sealed record InvoiceReading(Guid ServiceTypeId, string? Start, string? End);

/// <summary>An adjustment entered by the landlord. A deduction has a negative amount.</summary>
internal sealed record InvoiceCharge(string Description, decimal? AmountVnd);

internal sealed record BilledServiceType(string Name, string? MeterUnit);

/// <summary>What one payer of a contract owes for one month, read under the lock of the contract.</summary>
internal sealed record InvoiceSource(
    Guid PropertyId,
    DateOnly BillingMonth,
    IReadOnlyList<BillingTermSlice> Terms,
    int? RoomCapacity,
    IReadOnlyList<ServicePriceVersion> PriceHistory,
    IReadOnlyDictionary<Guid, BilledServiceType> ServiceTypes)
{
    /// <summary>The prices in force in the billing month.</summary>
    public IReadOnlyList<ServicePriceVersion> Prices { get; } = [.. PriceHistory.Where(price => price.EffectiveFrom <= BillingMonth &&
        (price.EffectiveToExclusive is null || BillingMonth < price.EffectiveToExclusive))];
}

internal sealed record InvoiceDraftLine(
    InvoiceItemType Type, Guid? ServiceTypeId, string Description, DateOnly PeriodStart, DateOnly PeriodEnd,
    string Unit, InvoiceReading? Reading, CalculatedInvoiceLine Calculated);

internal sealed record InvoiceDraft(InvoiceCalculationResult Calculation, IReadOnlyList<InvoiceDraftLine> Lines)
{
    public const int MaximumDescriptionLength = 255;
    private const string RentDescription = "Giá thuê";

    /// <summary>
    /// Splits rent, monthly and per-person services at every change of terms. A metered service has one pair of
    /// readings, so it has one line for the whole period.
    /// </summary>
    public static InvoiceDraft Create(InvoiceSource source, IReadOnlyList<InvoiceReading> readings, IReadOnlyList<InvoiceCharge> charges)
    {
        var (month, terms) = (source.BillingMonth, source.Terms);
        if (terms.Count == 0 || terms.Any(slice => slice.BillToUserId != terms[0].BillToUserId) ||
            terms.Zip(terms.Skip(1)).Any(pair => pair.First.EndExclusive != pair.Second.Start))
            throw new ArgumentException("An invoice covers one continuous period of one payer.", nameof(source));

        var period = new BillingDays(terms[0].Start, terms[^1].EndExclusive);
        var lines = new Dictionary<string, Func<CalculatedInvoiceLine, InvoiceDraftLine>>(StringComparer.Ordinal);
        var issues = new List<InvoiceIssue>();

        // The keys sort in the order of the lines on the invoice. They also break ties when a remaining dong is allocated.
        var rent = new List<RentSegment>();
        foreach (var slice in terms)
        {
            var key = $"1:{slice.Start:yyyyMMdd}";
            rent.Add(new(key, slice.MonthlyRent, Days(slice)));
            lines.Add(key, line => new(InvoiceItemType.Rent, null, RentDescription, slice.Start, slice.EndExclusive,
                InvoiceUnits.Month, null, line));
        }

        var prices = source.Prices;
        var usages = new List<ServiceUsage>();
        foreach (var price in prices)
        {
            var id = price.ServiceTypeId;
            var service = source.ServiceTypes[id];
            if (price.Method == ServicePricing.MeterReading)
            {
                var reading = readings.Where(item => item.ServiceTypeId == id).Take(2).ToArray() is [var only] ? only : null;
                var key = ServiceKey(id);
                usages.Add(new(key, $"2:{key}", period, null, Meter(reading?.Start), Meter(reading?.End)));
                lines.Add($"2:{key}", line => new(InvoiceItemType.Service, id, service.Name, period.Start!.Value,
                    period.EndExclusive!.Value, service.MeterUnit!, reading, line));
                continue;
            }

            foreach (var slice in terms)
            {
                var perPerson = price.Method == ServicePricing.PerPersonPerMonth;
                var key = $"2:{ServiceKey(id)}:{slice.Start:yyyyMMdd}";
                usages.Add(new(ServiceKey(id), key, Days(slice), perPerson ? slice.OccupantCount : null));
                lines.Add(key, line => new(InvoiceItemType.Service, id, service.Name, slice.Start, slice.EndExclusive,
                    perPerson ? InvoiceUnits.PersonMonth : InvoiceUnits.Month, null, line));
            }
        }

        // A reading that no price uses, or a second one for the same meter, is a mistake to show and not to drop.
        var metered = prices.Where(price => price.Method == ServicePricing.MeterReading).Select(price => price.ServiceTypeId).ToHashSet();
        issues.AddRange(readings.GroupBy(reading => reading.ServiceTypeId)
            .Where(group => group.Count() > 1 || !metered.Contains(group.Key))
            .Select(group => new InvoiceIssue(InvoiceIssueCode.InvalidMeterReading, $"2:{ServiceKey(group.Key)}")));

        var adjustments = new List<InvoiceAdjustment>();
        foreach (var (index, charge) in charges.Index())
        {
            var key = $"3:{index.ToString("D4", CultureInfo.InvariantCulture)}";
            adjustments.Add(new(key, charge.AmountVnd));
            if (!PropertySubmission.IsText(charge.Description, MaximumDescriptionLength))
                issues.Add(new(InvoiceIssueCode.InvalidDescription, key));
            lines.Add(key, line => new(charge.AmountVnd < 0 ? InvoiceItemType.Deduction : InvoiceItemType.Surcharge, null,
                charge.Description, period.Start!.Value, period.EndExclusive!.Value, "", null, line));
        }

        var charged = prices.Select(price => price.ServiceTypeId).Distinct().ToArray();
        var occupancy = terms.Select(slice => new VerifiedOccupancySegment(slice.Start, slice.EndExclusive,
            slice.OccupantCount, source.RoomCapacity)).ToArray();
        var result = InvoiceCalculation.CalculateBatch(source.PropertyId, month,
            new(source.PropertyId, month, charged, source.PriceHistory),
            [new("invoice", rent, usages, adjustments, OccupancySegments: occupancy)]).Single().Invoice;

        if (issues.Count != 0)
            return new(new(InvoiceCalculationState.Incomplete, null, null, [],
                [.. result.Issues, .. issues.Except(result.Issues)]), []);
        return new(result, [.. result.Lines.Select(line => lines[line.LineKey](line))]);
    }

    /// <summary>The service or the position of the adjustment that an issue of <see cref="Create"/> is about.</summary>
    public static (Guid? ServiceTypeId, int? ChargeIndex) Subject(string? lineKey) => lineKey switch
    {
        ['3', ':', .. var index] => (null, int.Parse(index, NumberStyles.None, CultureInfo.InvariantCulture)),
        ['2', ':', .. var rest] => (Guid.ParseExact(rest.Split(':')[0], "D"), null),
        _ => (Guid.TryParseExact(lineKey, "D", out var id) ? id : null, null)
    };

    private static BillingDays Days(BillingTermSlice slice) => new(slice.Start, slice.EndExclusive);
    private static string ServiceKey(Guid id) => id.ToString("D");
    private static MeterReading? Meter(string? text) => string.IsNullOrEmpty(text) ? null : new(text);
}

internal static class InvoiceUnits
{
    public const string Month = "month";
    public const string PersonMonth = "person-month";
}
