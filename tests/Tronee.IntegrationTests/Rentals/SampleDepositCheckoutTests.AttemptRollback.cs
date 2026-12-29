using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptRollbackAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid attemptId, Func<Task<bool>> reconcile)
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
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE FUNCTION reject_attempt_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'private-attempt-canary' USING ERRCODE = 'P6236';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_attempt_commit
                AFTER INSERT ON "SampleReceipts" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."Revision" = 6)
                EXECUTE FUNCTION reject_attempt_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => reconcile());
            Assert.Equal("P6236", Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_attempt_commit ON "SampleReceipts";
                DROP FUNCTION reject_attempt_commit();
                """));
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.Equal(3, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "SampleReceipts"
                WHERE "DepositId" = {sample.Key.DepositId}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT "Status" = 'Unknown' AND "ReceiptId" IS NULL AND "Fee" IS NULL AS "Value"
                FROM "SamplePayoutAttempts" WHERE "AttemptId" = {attemptId}
                """).SingleAsync());
            return true;
        });
    }
}
