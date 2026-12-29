using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckConfirmationGuardAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner)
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
        var id = sample.Key.DepositId;
        const int revision = 3;
        var proposalId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals"
            WHERE "ContractId" = {id} AND "Revision" = {revision}
            """).SingleAsync());
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE SEQUENCE confirmation_commit_attempt;
            CREATE FUNCTION reject_confirmation_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('confirmation_commit_attempt');
                RAISE EXCEPTION 'private-confirmation-canary';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_confirmation_commit
                AFTER INSERT ON "SampleConfirmations" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION reject_confirmation_commit();
            """));
        try
        {
            var path = $"/api/landlord/contracts/{id}/sample-deposit-proposals/{proposalId}/confirmations";
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            request.Content = JsonContent.Create(new { requestId = Guid.NewGuid(), expectedRevision = revision });
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            // nextval survives rollback, so an earlier HTTP 500 cannot satisfy this check.
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT is_called AS "Value" FROM confirmation_commit_attempt""").SingleAsync()));
            Assert.DoesNotContain("private-confirmation-canary", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_confirmation_commit ON "SampleConfirmations";
                DROP FUNCTION reject_confirmation_commit();
                DROP SEQUENCE confirmation_commit_attempt;
                """));
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.False(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "SampleConfirmations"
                    WHERE "ContractId" = {id} AND "Revision" = {revision}) AS "Value"
                """).SingleAsync());
            Assert.False(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "SampleConfirmationRequests"
                    WHERE "ContractId" = {id} AND "Revision" = {revision}) AS "Value"
                """).SingleAsync());
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            return true;
        });
    }
}
