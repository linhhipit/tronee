using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFinalLinkAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid lastId, Guid earlierId, Func<Task<bool>> replay)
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

            UPDATE "SampleSettlements" AS s SET "AttemptId" = a."AttemptId"
            FROM "SamplePayoutAttempts" AS a
            WHERE s."DepositId" = {0} AND s."Revision" = 8 AND s."SettledAt" IS NOT NULL
                AND s."AttemptId" = {1} AND a."AttemptId" = {2} AND a."RecipientId" = {3}
                AND a."DepositId" = s."DepositId" AND a."ProposalId" = s."ProposalId"
                AND a."Revision" = s."Revision" AND a."Status" = 'Succeeded'
            """;

        var id = sample.Key.DepositId;
        Assert.NotEqual(lastId, earlierId);
        Assert.Equal(1, await fixture.QueryAsync(db =>
            db.Database.ExecuteSqlRawAsync(update, id, lastId, earlierId, sample.Owner.Id)));
        try
        {
            Assert.False(await replay());
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 8);
        }
        finally
        {
            Assert.Equal(1, await fixture.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(update, id, earlierId, lastId, sample.Tenant.Id)));
            Assert.True(await replay());
        }
    }
}
