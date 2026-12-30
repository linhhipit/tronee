using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleCreditRollbackAsync(InvoiceTest test, Guid id, Func<Task<bool>> settle)
    {
        const string guard = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            """;
        var before = await AssertUnpaidAsync();
        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE FUNCTION reject_invoice_credit_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'private-credit-canary' USING ERRCODE = 'P6252';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_invoice_credit_commit
                AFTER INSERT ON "SampleInvoiceReceipts" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."InvoiceId" IS NOT NULL)
                EXECUTE FUNCTION reject_invoice_credit_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => settle());
            Assert.Equal("P6252", Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_invoice_credit_commit ON "SampleInvoiceReceipts";
                DROP FUNCTION reject_invoice_credit_commit();
                """));
        }

        Assert.Equal(before, await AssertUnpaidAsync());

        async Task<(Guid Transaction, Guid Request)> AssertUnpaidAsync()
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard));
            var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
            Assert.Equal(id, invoice.Id);
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Null(invoice.PaidAt);
            Assert.False(await test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM "SampleInvoiceReceipts") AS "Value" """).SingleAsync()));
            Assert.Empty(await PaymentNoticesAsync(test));
            var request = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
            Assert.Equal(id, request.InvoiceId);
            var transaction = Assert.Single(await test.RowsAsync<BankTransactionRow>());
            Assert.Equal(TransferReview.Candidate, transaction.Review);
            Assert.Equal(request.Id, transaction.PaymentRequestId);
            return (transaction.Id, request.Id);
        }
    }
}
