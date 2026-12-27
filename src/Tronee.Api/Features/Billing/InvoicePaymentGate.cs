using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing;

internal enum InvoiceQrState { Unknown, None, Issuing, Active, Closing, ClosedVerified }
internal enum InvoiceTransactionState { Unknown, Clear, Processing }
internal readonly record struct InvoicePaymentState(InvoiceQrState Qr, InvoiceTransactionState Transactions);

// Read local T08 records for the entire invoice (including earlier revisions) on the caller's locked DbContext.
internal interface IInvoicePaymentSource
{
    Task<InvoicePaymentState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken token);
}

internal enum InvoiceQrOutcome { Locked, NotFound, Editing, PaymentPending, Eligible }
internal sealed record InvoiceQrCheck(InvoiceQrOutcome Outcome, int? Revision = null, long? AmountVnd = null);

internal static class InvoicePaymentGate
{
    internal static bool AllowsChange(InvoiceStatus status, InvoicePaymentState state) =>
        InvoiceIssuing.CanChange(status) && state.Qr is InvoiceQrState.None or InvoiceQrState.ClosedVerified &&
        state.Transactions == InvoiceTransactionState.Clear;

    internal static bool AllowsQr(InvoiceStatus status, bool editing, InvoicePaymentState state) =>
        !editing && AllowsChange(status, state);

    // T08 must persist the reservation before committing this transaction. Eligibility alone never issues a QR.
    internal static async Task<InvoiceQrCheck> LockForQrAsync(TroneeDbContext db, IInvoicePaymentSource source,
        Guid invoiceId, Guid payerId, CancellationToken token)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("QR eligibility requires a ReadCommitted transaction.");

        var invoice = await db.Set<InvoiceRow>()
            .FromSql($"""SELECT * FROM "Invoices" WHERE "Id" = {invoiceId} AND "BillToUserId" = {payerId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (invoice is null)
            return new(InvoiceQrOutcome.NotFound);
        if (!InvoiceIssuing.CanChange(invoice.Status))
            return new(InvoiceQrOutcome.Locked);

        var editing = invoice.EditingStartedAt is not null;
        var state = editing ? default : await source.ReadQrStateAsync(invoice.Id, invoice.Revision, token);
        if (!AllowsQr(invoice.Status, editing, state))
            return new(editing ? InvoiceQrOutcome.Editing : InvoiceQrOutcome.PaymentPending);

        var amount = await db.Set<InvoiceItemRow>()
            .Where(item => item.InvoiceId == invoice.Id && item.Revision == invoice.Revision)
            .SumAsync(item => item.Amount, token);
        return amount > 0 && amount == decimal.Truncate(amount)
            ? new(InvoiceQrOutcome.Eligible, invoice.Revision, (long)amount)
            : new(InvoiceQrOutcome.Locked);
    }
}
