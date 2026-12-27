using Tronee.Api.Features.Billing;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class InvoicePaymentSource(PaymentStore store) : IInvoicePaymentSource
{
    public async Task<InvoicePaymentState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken token)
        => await store.ReadQrStateAsync(invoiceId, revision, token) switch
        {
            InvoiceQrState.None => new(Billing.InvoiceQrState.None, InvoiceTransactionState.Clear),
            InvoiceQrState.Reconciliation => new(Billing.InvoiceQrState.Unknown, InvoiceTransactionState.Processing),
            // A reservation is not proof of issuance or verified closure.
            _ => default
        };
}
