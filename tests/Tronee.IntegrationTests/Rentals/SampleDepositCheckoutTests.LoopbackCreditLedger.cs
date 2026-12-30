using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckLoopbackCreditLedgerAsync(RentalPostgresFixture fixture, Guid invoiceId,
        Guid requestId, Guid transactionId, long total, DateTimeOffset paidAt)
    {
        await fixture.QueryAsync(async db =>
        {
            var request = Assert.Single(await db.Set<PaymentRequestRow>().AsNoTracking()
                .Where(row => row.InvoiceId == invoiceId).ToListAsync());
            Assert.Equal(requestId, request.Id);
            Assert.Equal(1, request.Revision);
            Assert.Equal((decimal)total, request.Amount);

            var transaction = Assert.Single(await db.Set<BankTransactionRow>().AsNoTracking()
                .Where(row => row.PaymentRequestId == requestId || row.ReportedInvoiceId == invoiceId).ToListAsync());
            Assert.Equal(transactionId, transaction.Id);
            Assert.Equal(requestId, transaction.PaymentRequestId);
            Assert.Equal(invoiceId, transaction.ReportedInvoiceId);
            Assert.Equal(1, transaction.ReportedRevision);
            Assert.Equal(request.ReferenceCode, transaction.ReferenceCode);
            Assert.Equal(TransferReview.Candidate, transaction.Review);
            Assert.Equal(TransferDirection.Incoming, transaction.Direction);
            Assert.Equal((decimal)total, transaction.Amount);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row => row.Direction == TransferDirection.Outgoing));

            var receipt = Assert.Single(await db.Database.SqlQuery<LoopbackCreditReceipt>($"""
                SELECT "InvoiceId", "Revision", "PaymentRequestId", "BankTransactionId", "Amount", "CreditedAt", "VerifiedAt"
                FROM "SampleInvoiceReceipts"
                WHERE "InvoiceId" = {invoiceId}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """).ToListAsync());
            Assert.Equal(new LoopbackCreditReceipt(invoiceId, 1, requestId, transactionId, total, paidAt, paidAt), receipt);
            return true;
        });
    }

    private sealed record LoopbackCreditReceipt(Guid InvoiceId, int Revision, Guid PaymentRequestId,
        Guid BankTransactionId, decimal Amount, DateTimeOffset CreditedAt, DateTimeOffset VerifiedAt);
}
