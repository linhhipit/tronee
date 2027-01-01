using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Billing.Persistence;

// Invoice coverage is necessary but does not establish that reconciliation has finished.
internal static class TransferInvoiceEvidence
{
    internal static bool Covers(Guid contractId, DateOnly start, DateOnly endExclusive, DateTimeOffset now,
        Func<DateOnly, IReadOnlyList<BillingTermSlice>> termsForMonth,
        IReadOnlyList<InvoiceRow> invoices, IReadOnlyList<InvoiceLineEvidence> lines)
    {
        if (contractId == Guid.Empty || start >= endExclusive)
            return false;

        var byMonth = new Dictionary<DateOnly, InvoiceRow>();
        var ids = new HashSet<Guid>();
        foreach (var row in invoices.Where(x => x.RentalContractId == contractId))
        {
            if (row.Id == Guid.Empty || !ids.Add(row.Id) ||
                row.EditingStartedAt is not null)
                return false;
            if (row.Status == InvoiceStatus.Cancelled)
                continue;
            if (row.CancelledAt is not null || row.CancellationReason is not null ||
                !byMonth.TryAdd(row.BillingMonth, row))
                return false;
        }

        var today = RentalContract.LocalDate(now);
        var items = lines.ToLookup(x => (x.InvoiceId, x.Revision));
        // Derive the expected months from the rental interval, including a partial first or last month.
        for (var from = start; from < endExclusive;)
        {
            var month = new DateOnly(from.Year, from.Month, 1);
            var until = month.Year == endExclusive.Year && month.Month == endExclusive.Month
                ? endExclusive : month.AddMonths(1);
            if (until > today)
                break;
            if (!byMonth.Remove(month, out var row) || row.CreatedAt > row.IssuedAt ||
                row.IssuedAt > now || RentalContract.LocalDate(row.CreatedAt) < until ||
                row.PaidAt < row.IssuedAt || row.PaidAt > now ||
                (row.DueDate is null) != (row.Status == InvoiceStatus.NoPaymentRequired) ||
                row.DueDate <= RentalContract.LocalDate(row.IssuedAt))
                return false;

            var terms = termsForMonth(month);
            if (terms.Count == 0 || terms[0].Start != from || terms[^1].EndExclusive != until ||
                FinalInvoiceSource.State(row, items[(row.Id, row.Revision)].ToArray(), month, terms)
                    is not (BillingState.Paid or BillingState.ValidZero))
                return false;

            from = until;
        }

        // No effective invoices for a future month or outside this contract's rental interval.
        return byMonth.Count == 0;
    }
}
