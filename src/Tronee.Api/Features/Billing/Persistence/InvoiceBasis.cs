using System.Collections.Immutable;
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
        var allocation = new InvoiceAllocation();
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty || item.InvoiceId != invoice.Id || item.Revision != invoice.Revision ||
                (item.ItemType == InvoiceItemType.Service) != item.ServiceTypeId.HasValue ||
                item.PeriodStart < month || item.PeriodEnd.DayNumber > monthEnd ||
                item.ServiceTypeId == Guid.Empty || string.IsNullOrWhiteSpace(item.DescriptionSnapshot) ||
                allocation.Add(item.ItemType, item.PeriodStart, item.PeriodEnd, item.Details, item.Amount) is not { } amount ||
                !lines.TryAdd(item.Id, new(item, amount)))
                return null;
        }

        if (!allocation.Matches || allocation.Displayed <= 0)
            return null;

        var header = new Header(invoice.Id, invoice.InvoiceNumber, invoice.RentalContractId, invoice.BillToUserId,
            invoice.BillingMonth, invoice.CreatedAt, invoice.Revision, revision.IssuedByUserId, revision.IssuedAt, due);
        return new(header, [.. lines.Values], invoice.PaidAt);
    }
}
