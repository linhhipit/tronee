using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Billing.Persistence;

internal enum InvoiceStatus { Unpaid, Paid, NoPaymentRequired, Cancelled }

internal sealed record InvoiceRow
{
    public Guid Id { get; init; }
    public required string InvoiceNumber { get; init; }
    public Guid RentalContractId { get; init; }
    public Guid BillToUserId { get; init; }
    public DateOnly BillingMonth { get; init; }
    public DateOnly? DueDate { get; init; }
    public InvoiceStatus Status { get; init; }
    // The revision in force. Earlier ones stay as evidence in InvoiceRevisions and InvoiceItems.
    public int Revision { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    // When the revision in force was issued.
    public DateTimeOffset IssuedAt { get; init; }
    public DateTimeOffset? EditingStartedAt { get; init; }
    public DateTimeOffset? PaidAt { get; init; }
    public DateTimeOffset? CancelledAt { get; init; }
    public string? CancellationReason { get; init; }
}

// Written once, at each issue: who issued it, when, and the due date the payer was given (D57-187).
internal sealed record InvoiceRevisionRow
{
    public Guid InvoiceId { get; init; }
    public int Revision { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public Guid IssuedByUserId { get; init; }
    public DateOnly? DueDate { get; init; }
}

// Written once.
internal sealed record InvoiceItemRow
{
    internal const int QuantityFractionDigits = 10;

    public Guid Id { get; init; }
    public Guid InvoiceId { get; init; }
    public int Revision { get; init; }
    public InvoiceItemType ItemType { get; init; }
    public Guid? ServiceTypeId { get; init; }
    public required string DescriptionSnapshot { get; init; }
    public DateOnly PeriodStart { get; init; }
    public DateOnly PeriodEnd { get; init; }
    public required InvoiceItemDetails Details { get; init; }
    // This line's share of the total, which is rounded once (D57-125). It can differ by one dong from rounding the line itself.
    public decimal Amount { get; init; }

    public static InvoiceItemRow From(InvoiceDraftLine line, Guid id, Guid invoiceId, int revision) => new()
    {
        Id = id,
        InvoiceId = invoiceId,
        Revision = revision,
        ItemType = line.Type,
        ServiceTypeId = line.ServiceTypeId,
        DescriptionSnapshot = line.Description,
        PeriodStart = line.PeriodStart,
        PeriodEnd = line.PeriodEnd,
        Details = new(line.Calculated.Quantity.ToDecimalText(QuantityFractionDigits), line.Unit,
            line.Calculated.UnitPriceVnd.ToString("0.00", CultureInfo.InvariantCulture),
            new(line.Reading?.Start, line.Reading?.End)),
        Amount = line.Calculated.DisplayVnd
    };

    /// <summary>
    /// The amount before rounding, exactly as it was calculated at issue. Use it wherever a sum must not carry rounding,
    /// such as the commission base (Q12). It does not use the stored decimal quantity, which may be shortened.
    /// </summary>
    public ExactNumber ExactAmount() => ExactQuantity() * Decimal(Details.UnitPrice);

    private ExactNumber ExactQuantity()
    {
        if (ItemType is InvoiceItemType.Surcharge or InvoiceItemType.Deduction)
            return new(1, 1);

        if (Details.Inputs is { StartReading: { } start, EndReading: { } end })
            return Reading(end) - Reading(start);

        var months = new ExactNumber(PeriodEnd.DayNumber - PeriodStart.DayNumber,
            DateTime.DaysInMonth(PeriodStart.Year, PeriodStart.Month));
        return Details.Unit switch
        {
            InvoiceUnits.Month => months,
            InvoiceUnits.PersonMonth => new(months.Numerator * People(months), months.Denominator),
            _ => throw Corrupt()
        };
    }

    // The number of people is whole and the stored quantity is precise enough to give it back.
    private BigInteger People(ExactNumber months)
    {
        var quantity = new ExactNumber(1, 1) * Decimal(Details.Quantity);
        var people = new ExactNumber(quantity.Numerator * months.Denominator, quantity.Denominator * months.Numerator).RoundToWholeVnd();
        var exact = new ExactNumber(months.Numerator * people, months.Denominator);
        return exact.ToDecimalText(QuantityFractionDigits) == Details.Quantity ? people : throw Corrupt();
    }

    private ExactNumber Reading(string text) =>
        ExactNumber.TryParseReading(new(text), out var value) ? value : throw Corrupt();

    internal static decimal Decimal(string text) =>
        decimal.Parse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private InvalidOperationException Corrupt() => new($"Invoice item {Id} does not hold the values of a calculated line.");
}

// The four keys are fixed by the schema document.
internal sealed record InvoiceItemDetails(string Quantity, string Unit, string UnitPrice, InvoiceItemInputs Inputs);

internal sealed record InvoiceItemInputs(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StartReading,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EndReading);
