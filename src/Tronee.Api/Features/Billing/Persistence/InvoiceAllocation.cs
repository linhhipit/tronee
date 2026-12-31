using System.Buffers;
using System.Numerics;
using System.Text;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Billing.Persistence;

// Reconstruct the exact charges before accepting the integer VND allocated to each line.
internal sealed class InvoiceAllocation(bool checkGroupOrder = false, IReadOnlyList<BillingTermSlice>? terms = null)
{
    private readonly record struct Input(InvoiceItemType ItemType, DateOnly PeriodStart, DateOnly PeriodEnd,
        InvoiceItemDetails Details);

    private ExactNumber exact;
    private (ExactNumber, int) largestUnchanged;
    private (ExactNumber, int) smallestIncremented = (new(1, 1), 0);

    public BigInteger Displayed { get; private set; }

    public bool Matches => exact.Numerator.Sign >= 0 && Displayed <= InvoiceMoney.MaxWireWholeVnd &&
        exact.RoundToWholeVnd() == Displayed && largestUnchanged.CompareTo(smallestIncremented) <= 0;

    public ExactNumber? Add(InvoiceItemType type, DateOnly start, DateOnly end, InvoiceItemDetails details, decimal displayed)
    {
        if (displayed != decimal.Truncate(displayed) || ReadAmount(new(type, start, end, details)) is not { } amount ||
            !HasValidSign(type, amount) || decimal.Abs(displayed) > InvoiceMoney.MaxStoredWholeVnd)
            return null;

        var share = (BigInteger)displayed;
        var floor = amount.Floor(out var fraction);
        // The final invoice lacks the original keys within each group, but InvoiceDraft always
        // sorts rent before services and services before adjustments. Capture verifies its own snapshot.
        var priority = checkGroupOrder ? type switch
        {
            InvoiceItemType.Rent => 3,
            InvoiceItemType.Service => 2,
            _ => 1
        } : 0;
        var rank = (fraction, priority);
        if (share == floor)
        {
            if (rank.CompareTo(largestUnchanged) > 0)
                largestUnchanged = rank;
        }
        else
        {
            if (share != floor + 1 || fraction.Numerator.IsZero)
                return null;
            if (rank.CompareTo(smallestIncremented) < 0)
                smallestIncremented = rank;
        }

        exact += amount;
        Displayed += share;
        return amount;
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

    private ExactNumber? ReadQuantity(Input item)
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

            // Handover has the contract slices. The stored quantity alone cannot prove the headcount.
            if (terms is not null && !terms.Any(term => term.Start == item.PeriodStart &&
                term.EndExclusive == item.PeriodEnd && term.OccupantCount == people))
                return null;

            exact = new(months.Numerator * people, months.Denominator);
        }
        else if (details.Unit != InvoiceUnits.Month ||
            (terms is not null && !terms.Any(term => term.Start == item.PeriodStart && term.EndExclusive == item.PeriodEnd)))
            return null;

        return InvoiceItemRow.Decimal(exact.ToDecimalText(InvoiceItemRow.QuantityFractionDigits)) == quantity ? exact : null;
    }

    private ExactNumber? ReadAmount(Input item)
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
