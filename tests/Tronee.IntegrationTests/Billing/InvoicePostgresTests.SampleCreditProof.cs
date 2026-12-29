using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleCreditProofAsync(InvoiceTest test, Guid id, Guid requestId, Guid transactionId,
        DateTimeOffset creditedAt, DateTimeOffset verifiedAt, DateTimeOffset receivedAt, bool conflict = false)
    {
        var receipt = Assert.Single(await test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<SampleCreditProof>("""
            SELECT "InvoiceId", "Revision", "PaymentRequestId", "BankTransactionId", "Amount",
                   "CreditedAt", "VerifiedAt", "ReceivedAt"
            FROM "SampleInvoiceReceipts"
            WHERE length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """).ToListAsync()));

        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(id, invoice.Id);
        Assert.Equal(1, invoice.Revision);
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        Assert.Equal(creditedAt, invoice.PaidAt);
        var items = (await test.ItemsAsync()).Where(item => item.InvoiceId == id && item.Revision == invoice.Revision).ToArray();
        Assert.NotEmpty(items);
        var total = items.Sum(item => item.Amount);

        var request = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        Assert.Equal(requestId, request.Id);
        Assert.Equal(id, request.InvoiceId);
        Assert.Equal(invoice.Revision, request.Revision);
        Assert.Equal(total, request.Amount);
        Assert.True(request.CreatedAt <= creditedAt);

        var transaction = Assert.Single(await test.RowsAsync<BankTransactionRow>());
        Assert.Equal(transactionId, transaction.Id);
        Assert.Equal(requestId, transaction.PaymentRequestId);
        Assert.Equal(TransferReview.Candidate, transaction.Review);
        Assert.Equal(total, transaction.Amount);
        var conflicts = await test.RowsAsync<BankTransactionConflictRow>();
        if (conflict)
            Assert.Equal(transactionId, Assert.Single(conflicts).BankTransactionId);
        else
            Assert.Empty(conflicts);

        Assert.Equal(id, receipt.InvoiceId);
        Assert.Equal(invoice.Revision, receipt.Revision);
        Assert.Equal(requestId, receipt.PaymentRequestId);
        Assert.Equal(transactionId, receipt.BankTransactionId);
        Assert.Equal(total, receipt.Amount);
        Assert.Equal(creditedAt, receipt.CreditedAt);
        Assert.Equal(verifiedAt, receipt.VerifiedAt);
        Assert.Equal(receivedAt, receipt.ReceivedAt);
        Assert.True(receipt.CreditedAt <= receipt.VerifiedAt);
        Assert.True(receipt.VerifiedAt <= receipt.ReceivedAt);
        await AssertPaymentNoticesAsync(test, id, verifiedAt);
    }

    private sealed record SampleCreditProof(Guid InvoiceId, int Revision, Guid PaymentRequestId, Guid BankTransactionId,
        decimal Amount, DateTimeOffset CreditedAt, DateTimeOffset VerifiedAt, DateTimeOffset ReceivedAt);
}
