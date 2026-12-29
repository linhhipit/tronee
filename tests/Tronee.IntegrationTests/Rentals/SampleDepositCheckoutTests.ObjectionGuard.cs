using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckObjectionGuardAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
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
            CREATE SEQUENCE objection_commit_attempt;
            CREATE FUNCTION reject_objection_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('objection_commit_attempt');
                RAISE EXCEPTION 'private-objection-canary';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_objection_commit
                AFTER INSERT ON "SampleObjections" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION reject_objection_commit();
            """));
        try
        {
            const string reason = "private-objection-reason";
            long attempts = 0;
            foreach (var (prefix, token) in new[] { ("/api/landlord/contracts", owner), ("/api/contracts", tenant) })
            {
                var path = $"{prefix}/{id}/sample-deposit-proposals/{proposalId}/objections";
                using var request = new HttpRequestMessage(HttpMethod.Post, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = JsonContent.Create(new { requestId = Guid.NewGuid(), expectedRevision = revision, reason });
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
                // Sequence increments survive rollback. Each side must reach the deferred trigger.
                var count = await fixture.QueryAsync(db => db.Database.SqlQueryRaw<long>(
                    """SELECT CASE WHEN is_called THEN last_value ELSE 0 END AS "Value" FROM objection_commit_attempt""").SingleAsync());
                Assert.Equal(++attempts, count);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(reason, body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-objection-canary", body, StringComparison.Ordinal);
            }
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_objection_commit ON "SampleObjections";
                DROP FUNCTION reject_objection_commit();
                DROP SEQUENCE objection_commit_attempt;
                """));
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.False(await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM "SampleObjections" WHERE "Revision" = 3) AS "Value" """).SingleAsync());
            Assert.False(await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM "SampleObjectionRequests" WHERE "Revision" = 3) AS "Value" """).SingleAsync());
            Assert.Equal(2, await db.Set<NotificationRow>().CountAsync(row => row.Type == NotificationKind.DepositObjected));
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            return true;
        });
    }
}
