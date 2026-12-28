using System.Buffers;
using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Billing.Persistence;

/// <summary>Verified issue and lines with the current payment timestamp. Ownership and receipt still need separate evidence.</summary>
internal sealed class InvoiceBasis
{
    internal sealed record Header(Guid InvoiceId, string InvoiceNumber, Guid RentalContractId, Guid BillToUserId,
        DateOnly BillingMonth, DateTimeOffset CreatedAt, int Revision, Guid IssuedByUserId, DateTimeOffset IssuedAt, DateOnly DueDate);

    internal sealed record Line
    {
        // Record equality includes the full stored row. Equal products need not have equal inputs.
        private readonly InvoiceItemRow stored;

        internal Line(InvoiceItemRow item, ExactNumber exactAmount)
        {
            stored = item with
            {
                Details = item.Details with { Inputs = item.Details.Inputs with { } }
            };
            ExactAmount = exactAmount;
        }

        public Guid Id => stored.Id;
        internal DateOnly PeriodStart => stored.PeriodStart;
        internal DateOnly PeriodEnd => stored.PeriodEnd;
        internal decimal UnitPrice => InvoiceItemRow.Decimal(stored.Details.UnitPrice);
        public InvoiceItemType ItemType => stored.ItemType;
        public ExactNumber ExactAmount { get; }
        public decimal Amount => stored.Amount;
    }

    public Header Invoice { get; }
    public ImmutableArray<Line> Lines { get; }
    public DateTimeOffset? PaidAt { get; }

    private InvoiceBasis(Header invoice, ImmutableArray<Line> lines, DateTimeOffset? paidAt)
    {
        Invoice = invoice;
        Lines = lines;
        PaidAt = paidAt;
    }

    // The trusted issuer must retain this independently at issue. Two reads of today's rows cannot establish history.
    internal sealed class IssueSnapshot
    {
        private readonly InvoiceBasis basis;

        private IssueSnapshot(InvoiceBasis issued) => basis = issued;

        internal InvoiceBasis? Match(InvoiceRow? invoice, InvoiceRevisionRow? revision, IReadOnlyList<InvoiceItemRow>? items) =>
            Project(invoice, revision, items) is { } current && current.Invoice == basis.Invoice &&
            current.Lines.SequenceEqual(basis.Lines) ? current : null;

        public static IssueSnapshot? Capture(InvoiceRow? invoice, InvoiceRevisionRow? revision, IReadOnlyList<InvoiceItemRow>? items)
        {
            if (invoice?.Status != InvoiceStatus.Unpaid || invoice.EditingStartedAt is not null)
                return null;

            return Project(invoice, revision, items) is { } data ? new(data) : null;
        }
    }

    public static InvoiceBasis? Verify(IssueSnapshot? issued, InvoiceRow? invoice, InvoiceRevisionRow? revision,
        IReadOnlyList<InvoiceItemRow>? items) => issued?.Match(invoice, revision, items);

    private static InvoiceBasis? Project(InvoiceRow? invoice,
        InvoiceRevisionRow? revision, IReadOnlyList<InvoiceItemRow>? items)
    {
        // Compare the actual stored instants. Never guess a missing timestamp or tolerate a precision mismatch.
        if (invoice is null || revision is null || items is not { Count: > 0 } ||
            invoice.Id == Guid.Empty || invoice.Id != revision.InvoiceId || string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ||
            invoice.RentalContractId == Guid.Empty || invoice.BillToUserId == Guid.Empty || invoice.BillingMonth == default ||
            invoice.BillingMonth.Day != 1 || invoice.CreatedAt == default || invoice.IssuedAt < invoice.CreatedAt ||
            invoice.Revision <= 0 || invoice.Revision != revision.Revision ||
            revision.IssuedByUserId == Guid.Empty || invoice.IssuedAt == default || invoice.IssuedAt != revision.IssuedAt ||
            invoice.DueDate is not { } due || due == default || due != revision.DueDate ||
            invoice.Status is not (InvoiceStatus.Unpaid or InvoiceStatus.Paid) ||
            (invoice.Status == InvoiceStatus.Paid) != (invoice.PaidAt is not null) ||
            invoice.CancelledAt is not null || invoice.CancellationReason is not null)
            return null;

        // PeriodEnd is exclusive. The boundary after December 9999 has no DateOnly value.
        var month = invoice.BillingMonth;
        var monthEnd = month.DayNumber + DateTime.DaysInMonth(month.Year, month.Month);
        var lines = new SortedDictionary<Guid, Line>();
        var exact = default(ExactNumber);
        var displayed = BigInteger.Zero;
        var largestUnchanged = default(ExactNumber);
        var smallestIncremented = new ExactNumber(1, 1);
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty || item.InvoiceId != invoice.Id || item.Revision != invoice.Revision ||
                (item.ItemType == InvoiceItemType.Service) != item.ServiceTypeId.HasValue ||
                item.PeriodStart < month || item.PeriodEnd.DayNumber > monthEnd ||
                item.ServiceTypeId == Guid.Empty || string.IsNullOrWhiteSpace(item.DescriptionSnapshot) ||
                item.Amount != decimal.Truncate(item.Amount) || ReadAmount(item) is not { } amount ||
                !HasValidSign(item.ItemType, amount) ||
                !lines.TryAdd(item.Id, new(item, amount)))
                return null;

            var share = (BigInteger)item.Amount;
            var floor = amount.Floor(out var fraction);
            if (share == floor)
            {
                if (fraction.CompareTo(largestUnchanged) > 0)
                    largestUnchanged = fraction;
            }
            else
            {
                if (share != floor + 1 || fraction.Numerator.IsZero)
                    return null;
                if (fraction.CompareTo(smallestIncremented) < 0)
                    smallestIncremented = fraction;
            }

            exact += amount;
            displayed += share;
        }

        // The rounded total fixes the number of increments. Only tied fractions may straddle
        // the cutoff: the original LineKey used by InvoiceCalculation.Finish is not stored.
        if (displayed <= 0 || exact.RoundToWholeVnd() != displayed || largestUnchanged.CompareTo(smallestIncremented) > 0)
            return null;

        var header = new Header(invoice.Id, invoice.InvoiceNumber, invoice.RentalContractId, invoice.BillToUserId,
            invoice.BillingMonth, invoice.CreatedAt, invoice.Revision, revision.IssuedByUserId, revision.IssuedAt, due);
        return new(header, [.. lines.Values], invoice.PaidAt);
    }

    private static bool HasValidSign(InvoiceItemType type, ExactNumber amount) => type switch
    {
        InvoiceItemType.Rent or InvoiceItemType.Surcharge => amount.Numerator.Sign > 0,
        InvoiceItemType.Service => amount.Numerator.Sign >= 0, // A meter can be unchanged.
        InvoiceItemType.Deduction => amount.Numerator.Sign < 0,
        _ => false
    };

    private static bool HasValidPrice(string text, InvoiceItemType type)
    {
        // Decimal.Parse can round a long fraction to a valid cent value.
        var point = text.IndexOf('.');
        if (point >= 0 && text.AsSpan(point + 1).TrimEnd('0').Length > 2)
            return false;

        var price = InvoiceItemRow.Decimal(text);
        return InvoiceMoney.ValidateInput(price, type is InvoiceItemType.Surcharge or InvoiceItemType.Deduction) is null;
    }

    private static bool IsValidMeterUnit(string unit)
    {
        // BillingServiceTypes.MeterUnit is varchar(30). Count Unicode scalars, including padding.
        var remaining = unit.AsSpan();
        var count = 0;
        while (!remaining.IsEmpty)
        {
            if (++count > 30 || Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done ||
                rune.Value == 0)
                return false;

            remaining = remaining[consumed..];
        }

        return !string.IsNullOrWhiteSpace(unit);
    }

    private static ExactNumber? ReadQuantity(InvoiceItemRow item)
    {
        var details = item.Details;
        var text = details.Quantity.AsSpan();
        if (text.StartsWith("+"))
            text = text[1..];

        // Normalize only for comparison. Keep the original text in the line proof and
        // reject nonzero tails before decimal parsing can round them away.
        var point = text.IndexOf('.');
        var whole = point < 0 ? text : text[..point];
        var fraction = point < 0 ? ReadOnlySpan<char>.Empty : text[(point + 1)..];
        if (whole.IsEmpty || whole.ContainsAnyExceptInRange('0', '9') ||
            (point >= 0 && fraction.IsEmpty) || fraction.ContainsAnyExceptInRange('0', '9'))
            return null;

        fraction = fraction.TrimEnd('0');
        if (fraction.Length > InvoiceItemRow.QuantityFractionDigits)
            return null;

        if (item.ItemType is InvoiceItemType.Surcharge or InvoiceItemType.Deduction)
            return details.Unit.Length == 0 && details.Inputs.StartReading is null &&
                whole.TrimStart('0').SequenceEqual("1") && fraction.IsEmpty ? new ExactNumber(1, 1) : null;

        var quantity = InvoiceItemRow.Decimal(details.Quantity);
        if (details.Inputs is { StartReading: { } start, EndReading: { } end })
        {
            if (!IsValidMeterUnit(details.Unit) ||
                !ExactNumber.TryParseReading(new(start), out var first) ||
                !ExactNumber.TryParseReading(new(end), out var last))
                return null;

            var usage = last - first;
            return usage == new ExactNumber(1, 1) * quantity ? usage : null;
        }

        var months = new ExactNumber(item.PeriodEnd.DayNumber - item.PeriodStart.DayNumber,
            DateTime.DaysInMonth(item.PeriodStart.Year, item.PeriodStart.Month));
        var exact = months;
        if (details.Unit == InvoiceUnits.PersonMonth)
        {
            // Recover a candidate count, then check the writer's rounded representation below.
            var people = (new ExactNumber(months.Denominator, months.Numerator) * quantity).RoundToWholeVnd();
            if (people < 1 || people > InvoiceCalculation.MaxOccupants)
                return null;

            exact = new(months.Numerator * people, months.Denominator);
        }
        else if (details.Unit != InvoiceUnits.Month)
            return null;

        return InvoiceItemRow.Decimal(exact.ToDecimalText(InvoiceItemRow.QuantityFractionDigits)) == quantity ? exact : null;
    }

    private static ExactNumber? ReadAmount(InvoiceItemRow item)
    {
        if (item.Details is not { Inputs: { } inputs } details || string.IsNullOrWhiteSpace(details.UnitPrice) ||
            string.IsNullOrWhiteSpace(details.Quantity) || details.Unit is null ||
            (inputs.StartReading is null) != (inputs.EndReading is null) ||
            item.PeriodStart == default || item.PeriodEnd <= item.PeriodStart)
            return null;

        if (item.ItemType == InvoiceItemType.Rent && (details.Unit != InvoiceUnits.Month || inputs.StartReading is not null))
            return null;

        try
        {
            if (!HasValidPrice(details.UnitPrice, item.ItemType))
                return null;

            return ReadQuantity(item) * InvoiceItemRow.Decimal(details.UnitPrice);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            // A corrupt calculation cannot supply a basis. Never fall back to the displayed amount.
            return null;
        }
    }
}
