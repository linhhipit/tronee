using Microsoft.EntityFrameworkCore;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing.Persistence;

internal static class EarlyEndInvoices
{
    // The caller holds the same place and request locks as invoice issuance. An earlier
    // unpaid invoice, edit or transfer remains in force with its original payer.
    internal static Task<bool> OverlapAsync(TroneeDbContext db, Guid contractId, DateOnly end, CancellationToken token) =>
        db.Set<InvoiceRow>().AnyAsync(invoice =>
            invoice.RentalContractId == contractId && invoice.Status != InvoiceStatus.Cancelled &&
            (invoice.BillingMonth >= end || db.Set<InvoiceItemRow>().Any(line =>
                line.InvoiceId == invoice.Id && line.Revision == invoice.Revision &&
                (line.PeriodStart >= end || line.PeriodEnd > end))), token);
}
