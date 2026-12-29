using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckRetryLinkAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid pendingId, Guid failedId, Func<Task<bool>> replay)
    {
        const string update = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            UPDATE "SampleSettlements" AS s SET "AttemptId" = target."AttemptId"
            FROM "SamplePayoutAttempts" AS source
            JOIN "SamplePayoutAttempts" AS target
                USING ("DepositId", "ProposalId", "Revision", "PartId", "RecipientId", "Amount")
            WHERE s."DepositId" = {0} AND s."Revision" = 8 AND s."SettledAt" IS NULL
                AND s."AttemptId" = source."AttemptId" AND source."AttemptId" = {1} AND target."AttemptId" = {2}
                AND source."DepositId" = s."DepositId" AND source."ProposalId" = s."ProposalId"
                AND source."Revision" = s."Revision" AND source."RecipientId" = {3}
                AND source."Status" = {4} AND target."Status" = {5}
            """;

        var id = sample.Key.DepositId;
        Assert.NotEqual(pendingId, failedId);
        Assert.Equal(1, await fixture.QueryAsync(db =>
            db.Database.ExecuteSqlRawAsync(update, id, pendingId, failedId, sample.Tenant.Id, "Pending", "Failed")));
        try
        {
            Assert.False(await replay());
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 8);
        }
        finally
        {
            Assert.Equal(1, await fixture.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(update, id, failedId, pendingId, sample.Tenant.Id, "Failed", "Pending")));
            Assert.True(await replay());
        }
    }
}
