using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFailureRollbackAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid attemptId, Func<Task<bool>> lookup)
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
            CREATE FUNCTION reject_failure_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'private-failure-canary' USING ERRCODE = 'P6238';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_failure_commit
                AFTER UPDATE ON "SamplePayoutAttempts" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (OLD."Status" = 'Pending' AND NEW."Revision" = 6
                    AND NEW."Status" = 'Failed' AND NEW."Fee" = 300 AND NEW."ReceiptId" IS NULL)
                EXECUTE FUNCTION reject_failure_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => lookup());
            Assert.Equal("P6238", Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_failure_commit ON "SamplePayoutAttempts";
                DROP FUNCTION reject_failure_commit();
                """));
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.Equal(3, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM "SampleReceipts"
                WHERE "DepositId" = {sample.Key.DepositId}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT "AttemptId" = {attemptId} AND "Revision" = 6 AND "RecipientId" = {sample.Owner.Id}
                    AND "Status" = 'Pending' AND "ReceiptId" IS NULL AND "Fee" IS NULL
                    AND EXISTS (SELECT 1 FROM "SampleObjections" WHERE "ContractId" = {sample.Key.DepositId}
                        AND "Revision" = 6 AND "Side" = 'Tenant' AND "Actor" = {sample.Tenant.Id}) AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {sample.Key.DepositId}
                """).SingleAsync());
            return true;
        });
    }
}
