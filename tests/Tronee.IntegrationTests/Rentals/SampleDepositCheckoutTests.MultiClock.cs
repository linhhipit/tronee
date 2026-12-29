using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckMultiClockAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, DateTimeOffset approvedAt, Func<Task<bool>> replay)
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

            UPDATE "SampleConfirmations" SET "ConfirmedAt" = {0}
            WHERE "ContractId" = {1} AND "Revision" = 8 AND "Side" = 'Tenant' AND "ConfirmedAt" = {2}
            """;
        var id = sample.Key.DepositId;
        var original = await fixture.QueryAsync(db => db.Database.SqlQuery<DateTimeOffset>($"""
            SELECT "ConfirmedAt" AS "Value" FROM "SampleConfirmations"
            WHERE "ContractId" = {id} AND "Revision" = 8 AND "Side" = 'Tenant'
            """).SingleAsync());
        var now = fixture.Clock.Now;
        var late = approvedAt.AddSeconds(1);

        // Keep consent in the past so only its order relative to approval is invalid.
        try
        {
            fixture.Clock.Now = now.AddSeconds(2);
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(update, late, id, original)));
            try
            {
                await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 8);
                Assert.False(await replay());
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(update, original, id, late)));
            }
        }
        finally
        {
            fixture.Clock.Now = now;
        }
        Assert.True(await replay());
    }
}
