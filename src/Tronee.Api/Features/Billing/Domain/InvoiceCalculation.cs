using System.Numerics;

namespace Tronee.Api.Features.Billing.Domain;

internal static class InvoiceCalculation
{
    internal const int MaxOccupants = 100;

    // The caller supplies verified obligations for this property. Usage and included-service
    // keys are the service type IDs in Guid "D" format.
    public static IReadOnlyList<RoomInvoiceResult> CalculateBatch(
        Guid propertyId, DateOnly billingMonth, ServicePeriodPriceSource? source, IReadOnlyList<RoomInvoiceBasis> rooms)
    {
        var selection = ServicePeriodPrices.Select(propertyId, billingMonth, source);
        if (selection.Status is ServicePeriodPriceStatus.Selected or ServicePeriodPriceStatus.MissingActivePrices)
        {
            var prices = selection.Prices.Select(price =>
                new PropertyServicePrice(price.ServiceTypeId.ToString("D"), price.Method, price.UnitPriceVnd)).ToArray();
            var issues = selection.MissingServiceTypeIds.Select(serviceId =>
                new InvoiceIssue(InvoiceIssueCode.MissingServicePrices, serviceId.ToString("D"))).ToArray();
            return CalculateBatch(billingMonth, new ServicePrices(prices, issues), rooms);
        }

        var issueCode = selection.Status switch
        {
            ServicePeriodPriceStatus.InvalidPeriod => InvoiceIssueCode.InvalidPeriod,
            ServicePeriodPriceStatus.MissingConfiguration => InvoiceIssueCode.MissingServicePrices,
            _ => InvoiceIssueCode.InvalidConfiguration
        };
        var rejected = Blocked(InvoiceCalculationState.Incomplete, new InvoiceIssue(issueCode));
        return rooms.Select(room => new RoomInvoiceResult(room.RoomKey, rejected)).ToList().AsReadOnly();
    }

    // This entry point receives already selected prices for the property and billing month.
    // A loaded price list can be empty when the property has no separately billed services.
    public static InvoiceCalculationResult Calculate(
        DateOnly billingMonth, IReadOnlyList<PropertyServicePrice>? prices, RoomInvoiceBasis room) =>
        Calculate(billingMonth, ValidatePrices(prices), room);

    public static IReadOnlyList<RoomInvoiceResult> CalculateBatch(
        DateOnly billingMonth, IReadOnlyList<PropertyServicePrice>? prices, IReadOnlyList<RoomInvoiceBasis> rooms) =>
        CalculateBatch(billingMonth, ValidatePrices(prices), rooms);

    private static IReadOnlyList<RoomInvoiceResult> CalculateBatch(
        DateOnly billingMonth, ServicePrices prices, IReadOnlyList<RoomInvoiceBasis> rooms) =>
        rooms.Select(room => new RoomInvoiceResult(room.RoomKey, Calculate(billingMonth, prices, room)))
            .ToList().AsReadOnly();

    private static InvoiceCalculationResult Calculate(DateOnly month, ServicePrices prices, RoomInvoiceBasis room)
    {
        if (month.Day != 1)
            return Blocked(InvoiceCalculationState.Incomplete, new InvoiceIssue(InvoiceIssueCode.InvalidPeriod));

        if (room.HasSignedPriceConflict)
            return Blocked(InvoiceCalculationState.PriceConflict, new InvoiceIssue(InvoiceIssueCode.PriceConflict));

        var lines = new List<ExactLine>();
        var includedServices = room.ServicesIncludedInRent?.ToHashSet(StringComparer.Ordinal);
        var issues = prices.Issues.Where(issue =>
            issue.Code is not (InvoiceIssueCode.MissingServicePrices or InvoiceIssueCode.MissingRequiredData) ||
            issue.LineKey is null || includedServices?.Contains(issue.LineKey) != true).ToList();
        var lineKeys = new HashSet<string>(StringComparer.Ordinal);
        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);

        AddRentLines(room.Rent, month, daysInMonth, lines, issues, lineKeys);
        var billablePrices = prices.Valid.Where(price => includedServices?.Contains(price.ServiceKey) != true);
        AddServiceLines(billablePrices, room, month, daysInMonth, lines, issues, lineKeys);
        foreach (var adjustment in room.Adjustments)
        {
            if (!ValidateLineKey(adjustment.LineKey, lineKeys, issues))
                continue;

            var issue = InvoiceMoney.ValidateInput(adjustment.AmountVnd, isAdjustment: true);
            if (issue is { } error)
                issues.Add(new(error, adjustment.LineKey));
            else
                lines.Add(new(adjustment.LineKey, InvoiceLineKind.Adjustment, new(1, 1), adjustment.AmountVnd!.Value));
        }

        if (issues.Count != 0)
            return new(InvoiceCalculationState.Incomplete, null, null, [], issues.AsReadOnly());

        if (lines.Count == 0)
            return Blocked(InvoiceCalculationState.Empty, new InvoiceIssue(InvoiceIssueCode.Empty));

        return Finish(lines);
    }

    private static ServicePrices ValidatePrices(IReadOnlyList<PropertyServicePrice>? prices)
    {
        if (prices is null)
            return new([], [new(InvoiceIssueCode.MissingServicePrices)]);

        var valid = new List<PropertyServicePrice>();
        var issues = new List<InvoiceIssue>();
        foreach (var group in prices.GroupBy(price => price.ServiceKey, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(group.Key) || group.Count() != 1)
            {
                issues.Add(new(InvoiceIssueCode.InvalidConfiguration, group.Key));
                continue;
            }

            var price = group.Single();
            var issue = InvoiceMoney.ValidateInput(price.UnitPriceVnd);
            if (!Enum.IsDefined(price.Method))
                issue = InvoiceIssueCode.InvalidConfiguration;

            if (issue is { } error)
                issues.Add(new(error, price.ServiceKey));
            else
                valid.Add(price);
        }

        return new(valid, issues);
    }

    private static void AddRentLines(
        IReadOnlyList<RentSegment> rent, DateOnly month, int daysInMonth,
        List<ExactLine> lines, List<InvoiceIssue> issues, HashSet<string> lineKeys)
    {
        DateOnly? latestEnd = null;
        foreach (var segment in rent.OrderBy(segment => segment.Days.Start).ThenBy(segment => segment.LineKey, StringComparer.Ordinal))
        {
            var keyValid = ValidateLineKey(segment.LineKey, lineKeys, issues);
            var issue = ValidatePeriod(segment.Days, month, daysInMonth, out var days);
            if (issue is null)
            {
                // Segments are ordered by start date. A shared endpoint is valid in a half-open interval.
                if (segment.Days.Start < latestEnd)
                    issue = InvoiceIssueCode.OverlappingRent;
                if (latestEnd is null || segment.Days.EndExclusive > latestEnd)
                    latestEnd = segment.Days.EndExclusive;
            }

            issue ??= InvoiceMoney.ValidateInput(segment.MonthlyRentVnd);
            if (issue is { } error)
                issues.Add(new(error, segment.LineKey));
            else if (keyValid)
                lines.Add(new(segment.LineKey, InvoiceLineKind.Rent, new(days, daysInMonth), segment.MonthlyRentVnd!.Value));
        }
    }

    private static void AddServiceLines(
        IEnumerable<PropertyServicePrice> prices, RoomInvoiceBasis room, DateOnly month, int daysInMonth,
        List<ExactLine> lines, List<InvoiceIssue> issues, HashSet<string> lineKeys)
    {
        var usageByService = room.Services.ToLookup(usage => usage.ServiceKey, StringComparer.Ordinal);
        foreach (var price in prices)
        {
            var usages = usageByService[price.ServiceKey];
            if (!usages.Any())
            {
                issues.Add(new(InvoiceIssueCode.MissingRequiredData, price.ServiceKey));
                continue;
            }

            if (price.Method == ServicePricing.MeterReading && usages.Skip(1).Any())
            {
                issues.Add(new(InvoiceIssueCode.InvalidMeterReading, price.ServiceKey));
                continue;
            }

            DateOnly? latestEnd = null;
            foreach (var usage in usages.OrderBy(usage => usage.Days.Start).ThenBy(usage => usage.LineKey, StringComparer.Ordinal))
            {
                if (!ValidateLineKey(usage.LineKey, lineKeys, issues))
                    continue;

                var issue = GetServiceQuantity(price.Method, usage, room.OccupancySegments, month, daysInMonth, out var quantity);
                if (issue is null && usage.Days.Start < latestEnd)
                    issue = InvoiceIssueCode.OverlappingServiceUsage;

                if (issue is { } error)
                {
                    issues.Add(new(error, usage.LineKey));
                    continue;
                }

                latestEnd = usage.Days.EndExclusive;
                lines.Add(new(usage.LineKey, InvoiceLineKind.Service, quantity, price.UnitPriceVnd!.Value));
            }
        }
    }

    private static InvoiceIssueCode? GetServiceQuantity(
        ServicePricing method, ServiceUsage usage, IReadOnlyList<VerifiedOccupancySegment>? occupancySegments,
        DateOnly month, int daysInMonth, out ExactNumber quantity)
    {
        quantity = default;
        var issue = ValidatePeriod(usage.Days, month, daysInMonth, out var days);
        if (issue is not null)
            return issue;

        if (method == ServicePricing.MeterReading)
        {
            if (usage.StartReading is null || usage.EndReading is null)
                return InvoiceIssueCode.MissingRequiredData;
            if (!ExactNumber.TryParseReading(usage.StartReading, out var start) ||
                !ExactNumber.TryParseReading(usage.EndReading, out var end) || end.CompareTo(start) < 0)
                return InvoiceIssueCode.InvalidMeterReading;

            quantity = end - start;
            return null;
        }

        if (method == ServicePricing.PerPersonPerMonth)
        {
            if (usage.Occupants is not { } occupants)
                return InvoiceIssueCode.MissingRequiredData;
            if (occupants is <= 0 or > MaxOccupants)
                return InvoiceIssueCode.InvalidOccupantCount;
            if (occupancySegments is not null &&
                ValidateVerifiedOccupancy(usage.Days, occupants, occupancySegments) is { } occupancyIssue)
                return occupancyIssue;

            days *= occupants;
        }

        quantity = new(days, daysInMonth);
        return null;
    }

    private static InvoiceIssueCode? ValidateVerifiedOccupancy(
        BillingDays days, int occupants, IReadOnlyList<VerifiedOccupancySegment> segments)
    {
        VerifiedOccupancySegment? match = null;
        foreach (var segment in segments)
        {
            if (segment.EndExclusive <= days.Start || segment.Start >= days.EndExclusive)
                continue;
            if (match is not null)
                return InvoiceIssueCode.InvalidOccupantCount;

            match = segment;
        }

        if (match is null || match.Start > days.Start || match.EndExclusive < days.EndExclusive)
            return InvoiceIssueCode.MissingRequiredData;
        if (occupants != match.ContractOccupantCount || occupants > match.RoomCapacity)
            return InvoiceIssueCode.InvalidOccupantCount;

        return null;
    }

    private static InvoiceIssueCode? ValidatePeriod(BillingDays period, DateOnly month, int daysInMonth, out int days)
    {
        days = 0;
        if (period.Start is not { } start || period.EndExclusive is not { } end)
            return InvoiceIssueCode.MissingRequiredData;

        days = end.DayNumber - start.DayNumber;
        if (days <= 0 || start < month || end.DayNumber > month.DayNumber + daysInMonth)
            return InvoiceIssueCode.InvalidPeriod;

        return null;
    }

    private static bool ValidateLineKey(string key, HashSet<string> keys, List<InvoiceIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            issues.Add(new(InvoiceIssueCode.InvalidLineKey, key));
            return false;
        }

        if (!keys.Add(key))
        {
            issues.Add(new(InvoiceIssueCode.DuplicateLineKey, key));
            return false;
        }

        return true;
    }

    private static InvoiceCalculationResult Finish(List<ExactLine> lines)
    {
        ExactNumber exactTotal = default;
        BigInteger floorsTotal = default;
        var allocations = new List<LineAllocation>(lines.Count);
        foreach (var line in lines.OrderBy(line => line.Key, StringComparer.Ordinal))
        {
            if (BigInteger.Abs(line.Amount.Numerator) >= (InvoiceMoney.MaxWireWholeVnd + 1) * line.Amount.Denominator)
                return Blocked(InvoiceCalculationState.InvalidTotal, new InvoiceIssue(InvoiceIssueCode.OutOfRange, line.Key));

            exactTotal += line.Amount;
            var floor = line.Amount.Floor(out var fraction);
            floorsTotal += floor;
            allocations.Add(new(line, floor, fraction));
        }

        if (exactTotal.Numerator.Sign < 0)
            return Blocked(InvoiceCalculationState.InvalidTotal, new InvoiceIssue(InvoiceIssueCode.NegativeTotal));

        var totalVnd = exactTotal.RoundToWholeVnd();
        // The invoice total is a sum of stored lines and uses the Money wire range.
        if (totalVnd > InvoiceMoney.MaxWireWholeVnd)
            return Blocked(InvoiceCalculationState.InvalidTotal, new InvoiceIssue(InvoiceIssueCode.OutOfRange));

        // Each line contributes less than one dong above its floor. Distribute the document's
        // remaining dong by largest fractional part, breaking ties by the stable line key.
        var incrementedKeys = allocations.OrderByDescending(allocation => allocation.Fraction)
            .ThenBy(allocation => allocation.Line.Key, StringComparer.Ordinal)
            .Take((int)(totalVnd - floorsTotal))
            .Select(allocation => allocation.Line.Key)
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<CalculatedInvoiceLine>(lines.Count);
        foreach (var allocation in allocations)
        {
            var line = allocation.Line;
            var display = allocation.Floor + (incrementedKeys.Contains(line.Key) ? 1 : 0);
            // InvoiceItems.Amount stores the signed allocation in numeric(14,2).
            if (BigInteger.Abs(display) > InvoiceMoney.MaxStoredWholeVnd)
                return Blocked(InvoiceCalculationState.InvalidTotal, new InvoiceIssue(InvoiceIssueCode.OutOfRange, line.Key));

            result.Add(new(line.Key, line.Kind, line.Rate, line.Quantity, line.Amount, (long)display));
        }

        var state = totalVnd.IsZero ? InvoiceCalculationState.ZeroValid : InvoiceCalculationState.Ready;
        return new(state, exactTotal, (long)totalVnd, result.AsReadOnly(), []);
    }

    private static InvoiceCalculationResult Blocked(InvoiceCalculationState state, InvoiceIssue issue) =>
        new(state, null, null, [], [issue]);

    private sealed record ServicePrices(IReadOnlyList<PropertyServicePrice> Valid, IReadOnlyList<InvoiceIssue> Issues);

    private sealed record ExactLine(string Key, InvoiceLineKind Kind, ExactNumber Quantity, decimal Rate)
    {
        public ExactNumber Amount { get; } = Quantity * Rate;
    }

    private sealed record LineAllocation(ExactLine Line, BigInteger Floor, ExactNumber Fraction);
}
