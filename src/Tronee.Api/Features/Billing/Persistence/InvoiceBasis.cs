using System.Collections.Immutable;
using System.Numerics;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Billing.Persistence;

/// <summary>Agreement with the issued lines only. Payment, ownership and the winning receipt need separate evidence.</summary>
internal sealed class InvoiceBasis
{
    internal sealed record Header(Guid InvoiceId, string InvoiceNumber, Guid RentalContractId, Guid BillToUserId,
        DateOnly BillingMonth, DateTimeOffset CreatedAt, int Revision, Guid IssuedByUserId, DateTimeOffset IssuedAt, DateOnly DueDate);

    internal sealed record Line(Guid Id, InvoiceItemType ItemType, ExactNumber ExactAmount, decimal Amount);

    public Header Invoice { get; }
    public ImmutableArray<Line> Lines { get; }

    private InvoiceBasis(Header invoice, ImmutableArray<Line> lines)
    {
        Invoice = invoice;
        Lines = lines;
    }

    // The trusted issuer must retain this independently at issue. Two reads of today's rows cannot establish history.
    internal sealed class IssueSnapshot
    {
        private readonly InvoiceBasis basis;

        private IssueSnapshot(Header invoice, ImmutableArray<Line> lines) => basis = new(invoice, lines);

        internal InvoiceBasis? Match(InvoiceRow? invoice, InvoiceRevisionRow? revision, IReadOnlyList<InvoiceItemRow>? items) =>
            Project(invoice, revision, items) is { } current && current.Invoice == basis.Invoice &&
            current.Lines.SequenceEqual(basis.Lines) ? basis : null;

        public static IssueSnapshot? Capture(InvoiceRow? invoice, InvoiceRevisionRow? revision, IReadOnlyList<InvoiceItemRow>? items)
        {
            if (invoice?.Status != InvoiceStatus.Unpaid || invoice.EditingStartedAt is not null)
                return null;

            return Project(invoice, revision, items) is { } data ? new(data.Invoice, data.Lines) : null;
        }
    }

    public static InvoiceBasis? Verify(IssueSnapshot? issued, InvoiceRow? invoice, InvoiceRevisionRow? revision,
        IReadOnlyList<InvoiceItemRow>? items) => issued?.Match(invoice, revision, items);

    private static (Header Invoice, ImmutableArray<Line> Lines)? Project(InvoiceRow? invoice,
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

        var lines = new SortedDictionary<Guid, Line>();
        var exact = default(ExactNumber);
        var displayed = BigInteger.Zero;
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty || item.InvoiceId != invoice.Id || item.Revision != invoice.Revision ||
                item.ItemType is not (InvoiceItemType.Rent or InvoiceItemType.Service or InvoiceItemType.Surcharge or InvoiceItemType.Deduction) ||
                (item.ItemType == InvoiceItemType.Service) != item.ServiceTypeId.HasValue ||
                item.ServiceTypeId == Guid.Empty || string.IsNullOrWhiteSpace(item.DescriptionSnapshot) ||
                item.Amount != decimal.Truncate(item.Amount) || ReadAmount(item) is not { } amount ||
                !lines.TryAdd(item.Id, new(item.Id, item.ItemType, amount, item.Amount)))
                return null;

            exact += amount;
            displayed += (BigInteger)item.Amount;
        }

        if (displayed <= 0 || exact.RoundToWholeVnd() != displayed)
            return null;

        var header = new Header(invoice.Id, invoice.InvoiceNumber, invoice.RentalContractId, invoice.BillToUserId,
            invoice.BillingMonth, invoice.CreatedAt, invoice.Revision, revision.IssuedByUserId, revision.IssuedAt, due);
        return (header, [.. lines.Values]);
    }

    private static ExactNumber? ReadAmount(InvoiceItemRow item)
    {
        if (item.Details is not { Inputs: { } inputs } details || string.IsNullOrWhiteSpace(details.UnitPrice) ||
            string.IsNullOrWhiteSpace(details.Quantity) || details.Unit is null ||
            (inputs.StartReading is null) != (inputs.EndReading is null) ||
            item.PeriodStart == default || item.PeriodEnd <= item.PeriodStart)
            return null;

        try
        {
            return item.ExactAmount();
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            // A corrupt calculation cannot supply a basis. Never fall back to the displayed amount.
            return null;
        }
    }
}
