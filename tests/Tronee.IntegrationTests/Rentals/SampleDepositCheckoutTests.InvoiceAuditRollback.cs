using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceAuditRollbackAsync(RentalPostgresFixture fixture, HttpClient client,
        string token, Guid disputeId, string reason)
    {
        const string action = "sample-invoice-dispute-viewed";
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
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM "SampleInvoiceDisputes" WHERE "DisputeId" <> {disputeId}) AS "Value"
            """).SingleAsync()));
        var before = await ViewCountAsync();

        // Trigger DDL only interpolates a typed UUID and a fixed action.
        var setup = guard + $"""
            CREATE SEQUENCE invoice_audit_commit_attempt;
            CREATE FUNCTION reject_invoice_audit_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('invoice_audit_commit_attempt');
                RAISE EXCEPTION 'private-invoice-audit-canary';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_invoice_audit_commit
                AFTER INSERT ON "AdminAuditEvents" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."TargetId" = '{disputeId:D}'::uuid AND NEW."Action" = '{action}')
                EXECUTE FUNCTION reject_invoice_audit_commit();
            """;
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(setup));
        try
        {
            using var response = await ReceiptRequestAsync(client, "/api/admin/sample-invoice-disputes", token);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(reason.Trim(), body, StringComparison.Ordinal);
            Assert.DoesNotContain(JsonSerializer.Serialize(reason.Trim()), body, StringComparison.Ordinal);
            Assert.DoesNotContain("private-invoice-audit-canary", body, StringComparison.Ordinal);
            Assert.DoesNotContain(disputeId.ToString(), body, StringComparison.OrdinalIgnoreCase);
            foreach (var field in new[] { "items", "total", "disputeId", "invoiceId", "reason", "revision", "createdAt" })
                Assert.DoesNotContain($"\"{field}\"", body, StringComparison.OrdinalIgnoreCase);

            // nextval survives rollback. No view on the page may survive with it.
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT is_called AS "Value" FROM invoice_audit_commit_attempt""").SingleAsync()));
            Assert.Equal(before, await ViewCountAsync());
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_invoice_audit_commit ON "AdminAuditEvents";
                DROP FUNCTION reject_invoice_audit_commit();
                DROP SEQUENCE invoice_audit_commit_attempt;
                """));
        }

        Task<int> ViewCountAsync() => fixture.QueryAsync(db => db.Set<AdminAuditEvent>()
            .CountAsync(row => row.Action == action));
    }
}
