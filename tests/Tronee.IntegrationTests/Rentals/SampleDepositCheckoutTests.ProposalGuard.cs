using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalGuardAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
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
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE SEQUENCE proposal_commit_attempt;
            CREATE FUNCTION reject_proposal_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('proposal_commit_attempt');
                RAISE EXCEPTION 'private-proposal-canary';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_proposal_commit
                AFTER INSERT ON "SampleProposals" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION reject_proposal_commit();
            """));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/landlord/contracts/{id}/sample-deposit-proposals");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            request.Content = JsonContent.Create(new
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 0,
                landlordAmount = 0m,
                evidenceReference = (string?)null
            });
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            // nextval survives rollback, so an earlier HTTP 500 cannot satisfy this check.
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT is_called AS "Value" FROM proposal_commit_attempt""").SingleAsync()));
            Assert.DoesNotContain("private-proposal-canary", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_proposal_commit ON "SampleProposals";
                DROP FUNCTION reject_proposal_commit();
                DROP SEQUENCE proposal_commit_attempt;
                """));
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.False(await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM "SampleProposals") AS "Value" """).SingleAsync());
            Assert.False(await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM "SampleProposalRequests") AS "Value" """).SingleAsync());
            Assert.False(await db.Set<NotificationRow>().AnyAsync(row => row.Type == NotificationKind.DepositProposed));

            var request = await db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id);
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
            var hold = await RentalHolds.ForTarget(db, request.Target()).SingleAsync();
            Assert.True(hold.IsSigned);
            Assert.Equal((contract.StartDate, contract.EndDate), (hold.Start, hold.End));
            return true;
        });
    }
}
