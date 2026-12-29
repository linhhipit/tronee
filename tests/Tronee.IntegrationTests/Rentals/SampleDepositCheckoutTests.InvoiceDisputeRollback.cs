using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputeRollbackAsync(RentalPostgresFixture fixture, HttpClient client,
        string tenant, Guid invoiceId, int revision)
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
        await CheckPaidWithoutDisputeAsync();
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE SEQUENCE invoice_dispute_commit_attempt;
            CREATE FUNCTION reject_invoice_dispute_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('invoice_dispute_commit_attempt');
                RAISE EXCEPTION 'private-invoice-dispute-canary';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_invoice_dispute_commit
                AFTER INSERT ON "SampleInvoiceDisputes" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION reject_invoice_dispute_commit();
            """));
        try
        {
            const string reason = "private-invoice-dispute-reason";
            using var response = await ReceiptRequestAsync(client, $"/api/invoices/{invoiceId}/sample-disputes",
                tenant, new { revision, reason });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(reason, body, StringComparison.Ordinal);
            Assert.DoesNotContain("private-invoice-dispute-canary", body, StringComparison.Ordinal);

            // Sequence changes survive rollback and prove the insert reached the deferred trigger.
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT is_called AS "Value" FROM invoice_dispute_commit_attempt""").SingleAsync()));
            await CheckPaidWithoutDisputeAsync();
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_invoice_dispute_commit ON "SampleInvoiceDisputes";
                DROP FUNCTION reject_invoice_dispute_commit();
                DROP SEQUENCE invoice_dispute_commit_attempt;
                """));
        }

        async Task CheckPaidWithoutDisputeAsync()
        {
            var invoice = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                .SingleAsync(row => row.Id == invoiceId));
            Assert.Equal(InvoiceStatus.Paid, invoice.Status);
            Assert.Equal(revision, invoice.Revision);
            Assert.False(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "SampleInvoiceDisputes" WHERE "InvoiceId" = {invoiceId}) AS "Value"
                """).SingleAsync()));
        }
    }
}
