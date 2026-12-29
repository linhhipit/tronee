using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashRollsBackBeforeCommit()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var outbox = await OutboxIdsAsync(test);
        var path = $"/{id}/sample-cash";
        var body = new { revision = 1 };

        // The fixture sets search_path to its single private schema.
        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$' THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;
            CREATE SEQUENCE cash_commit_attempt;
            CREATE FUNCTION reject_cash_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('cash_commit_attempt');
                RAISE EXCEPTION 'private-cash-canary %', NEW."InvoiceNumber";
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_cash_commit
                AFTER UPDATE ON "Invoices" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (OLD."Status" = 'Unpaid' AND NEW."Status" = 'Paid' AND NEW."PaidAt" IS NOT NULL)
                EXECUTE FUNCTION reject_cash_commit();
            """));

        var error = await PostAsync(test, path, body, HttpStatusCode.InternalServerError);
        Assert.Equal(500, error.GetProperty("status").GetInt32());
        Assert.Equal("An unexpected error occurred.", Text(error, "title"));
        Assert.False(error.TryGetProperty("detail", out _));
        Assert.DoesNotContain("private-cash-canary", error.GetRawText(), StringComparison.Ordinal);

        // Sequence advances survive rollback, so an earlier unrelated HTTP 500 cannot pass.
        Assert.True(await test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
            """SELECT is_called AS "Value" FROM cash_commit_attempt""").SingleAsync()));
        var unpaid = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(InvoiceStatus.Unpaid, unpaid.Status);
        Assert.Null(unpaid.PaidAt);
        Assert.Empty(await PaymentNoticesAsync(test));
        Assert.Equal(outbox, await OutboxIdsAsync(test));
        Assert.DoesNotContain(unpaid.InvoiceNumber, error.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString(), error.GetRawText(), StringComparison.OrdinalIgnoreCase);

        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER reject_cash_commit ON "Invoices";
            DROP FUNCTION reject_cash_commit();
            DROP SEQUENCE cash_commit_attempt;
            """));
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        var receipt = await PostAsync(test, path, body, HttpStatusCode.OK);
        Assert.Equal(id, receipt.GetProperty("invoiceId").GetGuid());
        Assert.Equal("Paid", Text(receipt, "status"));
        var paidAt = receipt.GetProperty("paidAt").GetDateTimeOffset();
        Assert.Equal(test.Rentals.Clock.Now, paidAt);
        await AssertPaymentNoticesAsync(test, id, paidAt);
        Assert.Equal(outbox, await OutboxIdsAsync(test));
        Assert.Equal(unpaid with { Status = InvoiceStatus.Paid, PaidAt = paidAt },
            Assert.Single(await test.RowsAsync<InvoiceRow>()));
    }
}
