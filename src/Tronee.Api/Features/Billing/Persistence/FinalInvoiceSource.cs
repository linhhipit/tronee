using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing.Persistence;

internal sealed record InvoiceLineEvidence(Guid InvoiceId, int Revision, DateTimeOffset IssuedAt, DateOnly? DueDate,
    InvoiceItemType Type, DateOnly Start, DateOnly End, InvoiceItemDetails Details, decimal Amount);

internal sealed record IssuedInvoiceEvidence(Guid InvoiceId, string InvoiceNumber, int Revision, Guid RentalContractId,
    Guid BillToUserId, DateOnly BillingMonth, BillingState State)
{
    internal string Reference => FormattableString.Invariant($"invoice/{InvoiceId:D}/revision/{Revision}");
}

// T06's current facts keep only the states for earlier invoices. Billing retains their references in Evidence.
internal sealed record HandoverInvoices(FinalInvoiceFacts Facts, IReadOnlyList<IssuedInvoiceEvidence> Evidence, bool HasOpenEdit);

internal sealed class FinalInvoiceSource(TroneeDbContext db) : IFinalInvoiceSource
{
    public async Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token) =>
        (await ReadAsync(contract, token)).Facts;

    // Call inside TransactLockedAsync after applying due appendices. The target and request locks prevent new issues.
    // No T08 dispute source yet. These facts alone cannot authorize settlement.
    internal async Task<HandoverInvoices> ReadAsync(RentalContract contract, CancellationToken token)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Handover requires the caller's ReadCommitted contract transaction.");

        var id = contract.RentalRequestId;
        var last = contract.Terms.EndDate.AddDays(-1);
        var month = new DateOnly(last.Year, last.Month, 1);
        var terms = contract.BillingTerms(month, contract.Terms.EndDate);
        var invoices = await db.Set<InvoiceRow>().FromSql($"""
            SELECT * FROM "Invoices"
            WHERE "RentalContractId" = {id} AND "Status" <> 'Cancelled'
            ORDER BY "Id" FOR UPDATE
            """).AsNoTracking().ToListAsync(token);

        // Lock first, then read the immutable revision and its lines with a fresh ReadCommitted snapshot.
        var ids = invoices.Select(x => x.Id).ToArray();
        var lines = await (from invoice in db.Set<InvoiceRow>()
                           where ids.Contains(invoice.Id)
                           join revision in db.Set<InvoiceRevisionRow>()
                               on new { InvoiceId = invoice.Id, invoice.Revision } equals new { revision.InvoiceId, revision.Revision }
                           join item in db.Set<InvoiceItemRow>()
                               on new { revision.InvoiceId, revision.Revision } equals new { item.InvoiceId, item.Revision }
                           select new InvoiceLineEvidence(item.InvoiceId, item.Revision, revision.IssuedAt, revision.DueDate,
                               item.ItemType, item.PeriodStart, item.PeriodEnd, item.Details, item.Amount))
            .ToListAsync(token);
        return Project(id, month, terms, invoices, lines);
    }

    internal static HandoverInvoices Project(Guid contractId, DateOnly month, IReadOnlyList<BillingTermSlice> terms,
        IEnumerable<InvoiceRow> invoices, IEnumerable<InvoiceLineEvidence> lines)
    {
        var items = lines.ToLookup(x => (x.InvoiceId, x.Revision));
        var evidence = new List<IssuedInvoiceEvidence>();
        var hasOpenEdit = false;
        foreach (var row in invoices.Where(x => x.RentalContractId == contractId && x.Status != InvoiceStatus.Cancelled)
                     .OrderBy(x => x.BillingMonth).ThenBy(x => x.Id))
        {
            hasOpenEdit |= row.EditingStartedAt is not null;
            var state = State(row, items[(row.Id, row.Revision)].ToArray(), month, terms);
            evidence.Add(new(row.Id, row.InvoiceNumber, row.Revision, contractId, row.BillToUserId, row.BillingMonth, state));
        }

        var earlier = evidence.Where(x => x.BillingMonth < month).Select(x => x.State).ToArray();
        // The unique index allows one effective invoice per contract, payer and month. Require a one-to-one
        // match with explicit contract history. A shortened contract cannot silently drop a later invoice.
        var remaining = evidence.Where(x => x.BillingMonth >= month).ToArray();
        var unambiguous = remaining.Length == terms.Count && remaining.All(x => x.BillingMonth == month) &&
            remaining.DistinctBy(x => x.InvoiceId).Count() == terms.Count &&
            terms.DistinctBy(x => x.BillToUserId).Count() == terms.Count &&
            terms.Zip(terms.Skip(1)).All(pair => pair.First.EndExclusive == pair.Second.Start);
        var facts = terms.Select(term =>
        {
            var matches = remaining.Where(x => x.BillToUserId == term.BillToUserId).ToArray();
            return unambiguous && matches is [{ State: not BillingState.Missing } invoice]
                ? new FinalInvoiceEvidence(term, invoice.State, invoice.Reference)
                : new FinalInvoiceEvidence(term, BillingState.Missing, string.Empty);
        }).ToArray();
        return new(new(facts, earlier), evidence.AsReadOnly(), hasOpenEdit);
    }

    private static BillingState State(InvoiceRow row, InvoiceLineEvidence[] lines, DateOnly month,
        IReadOnlyList<BillingTermSlice> terms)
    {
        var start = row.BillingMonth;
        if (row.Id == Guid.Empty || row.RentalContractId == Guid.Empty || row.BillToUserId == Guid.Empty ||
            row.Revision < 1 || string.IsNullOrWhiteSpace(row.InvoiceNumber) || start.Day != 1 || start > month ||
            start is { Year: 9999, Month: 12 } ||
            lines.Any(x => x.IssuedAt != row.IssuedAt || x.DueDate != row.DueDate || x.Start < start ||
                x.End <= x.Start || x.End > start.AddMonths(1)))
            return BillingState.Missing;

        var rents = lines.Where(x => x.Type == InvoiceItemType.Rent).ToArray();
        if (rents.Length == 0) return BillingState.Missing;
        if (start == month)
        {
            var allocation = new InvoiceAllocation(checkGroupOrder: true, terms: terms);
            foreach (var line in lines)
            {
                if (allocation.Add(line.Type, line.Start, line.End, line.Details, line.Amount) is null)
                    return BillingState.Missing;
            }
            if (!allocation.Matches)
                return BillingState.Missing;

            // A monthly invoice cannot establish multiple responsibilities. Never split a total between tenants.
            if (terms.Where(t => t.BillToUserId == row.BillToUserId).ToArray() is not [var term] ||
                rents is not [var rent] ||
                rent.Start != term.Start || rent.End != term.EndExclusive ||
                !decimal.TryParse(rent.Details.UnitPrice, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) ||
                price != term.MonthlyRent || lines.Any(x => x.Start < term.Start || x.End > term.EndExclusive))
                return BillingState.Missing;
        }

        var total = lines.Sum(x => x.Amount);
        return row.Status switch
        {
            InvoiceStatus.Paid when row.PaidAt is not null && total > 0 => BillingState.Paid,
            InvoiceStatus.NoPaymentRequired when row.PaidAt is null && total == 0 => BillingState.ValidZero,
            InvoiceStatus.Unpaid when row.PaidAt is null && total > 0 => BillingState.Outstanding,
            _ => BillingState.Missing
        };
    }
}
