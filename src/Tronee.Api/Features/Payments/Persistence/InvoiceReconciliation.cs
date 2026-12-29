using Tronee.Api.Features.Billing;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class InvoiceReconciliation(TroneeDbContext db) : IInvoiceReconciliation
{
    // A reservation is not evidence of money. Only a stored request link establishes
    // the obligation here, never an invoice ID merely asserted by the sender.
    public IQueryable<Guid> PendingInvoiceIds() =>
        from request in db.Set<PaymentRequestRow>()
        where request.InvoiceId != null &&
            (db.Set<BankTransactionRow>().Any(row => row.PaymentRequestId == request.Id) ||
             db.Set<BankTransactionConflictRow>().Any(row => row.PaymentRequestId == request.Id))
        select request.InvoiceId!.Value;
}
