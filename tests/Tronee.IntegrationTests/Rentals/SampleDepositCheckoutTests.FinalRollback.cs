using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFinalRollbackAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid attemptId, Func<Task<bool>> lookup)
    {
        await AssertPendingAsync();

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
            CREATE FUNCTION reject_final_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'private-final-canary' USING ERRCODE = 'P6240';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_final_commit
                AFTER UPDATE ON "RentalDeposits" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (OLD."Status" = 'Held' AND NEW."Status" = 'Settled')
                EXECUTE FUNCTION reject_final_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => lookup());
            Assert.Equal("P6240", Assert.IsType<PostgresException>(error.GetBaseException()).SqlState);
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_final_commit ON "RentalDeposits";
                DROP FUNCTION reject_final_commit();
                """));
        }

        await AssertPendingAsync();

        Task<bool> AssertPendingAsync() => fixture.QueryAsync(async db =>
        {
            var id = sample.Key.DepositId;
            Assert.False(await db.Set<NotificationRow>().AnyAsync(row =>
                row.Type == NotificationKind.DepositSettled && row.TargetId == id));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT c."Status" = 'Completed' AND d."Status" = 'Held' AS "Value"
                FROM "RentalContracts" c JOIN "RentalDeposits" d USING ("RentalRequestId")
                WHERE c."RentalRequestId" = {id}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT count(*) = 6 AND sum("Amount") + 3500000 = {sample.Confirmed.Amount}
                    AND count(*) FILTER (WHERE "AttemptId" = {attemptId}) = 0 AS "Value"
                FROM "SampleReceipts" WHERE "DepositId" = {id}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT "Revision" = 8 AND "RecipientId" = {sample.Tenant.Id} AND "Amount" = 3500000
                    AND "Status" = 'Pending' AND "Fee" IS NULL AND "ReceiptId" IS NULL AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id} AND "AttemptId" = {attemptId}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT "Status" = 'Pending' AND "Fee" IS NULL AND "ReceiptId" IS NULL AS "Value"
                FROM "SamplePayoutAudit" WHERE "DepositId" = {id} AND "AttemptId" = {attemptId}
                """).SingleAsync());
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT "AttemptId" = {attemptId} AND "Revision" = 8 AND "SettledAt" IS NULL AS "Value"
                FROM "SampleSettlements" WHERE "DepositId" = {id}
                """).SingleAsync());
            return true;
        });
    }
}
