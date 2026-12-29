using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReturnGuardAsync(RentalPostgresFixture fixture, ObservedCheckout sample)
    {
        const string evidence = "fixture/rollback";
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
        var request = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().SingleAsync(row => row.Id == id));
        var target = request.Target();
        var contract = await ContractAsync();
        var deposit = await DepositAsync();
        Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
        Assert.Null(contract.ReturnedAt);
        Assert.Null(contract.ReturnEvidenceReference);
        Assert.Equal(RentalDepositStatus.Held, deposit.Status);

        var midnight = VietnamCalendar.StartOf(contract.EndDate);
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard));
        await RejectAsync(null, evidence);
        await RejectAsync(midnight, null);
        await RejectAsync(midnight, "");
        await RejectAsync(midnight, " \t\u00a0\u3000");
        await RejectAsync(midnight.AddMicroseconds(-1), evidence);
        await RejectAsync(midnight, evidence, RentalContractStatus.Active);
        await AssertUnreturnedAsync();

        var owner = await fixture.LoginAtAsync(sample.Owner, fixture.Clock.Now);
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE SEQUENCE return_commit_attempt;
            CREATE FUNCTION reject_return_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                PERFORM nextval('return_commit_attempt');
                RAISE EXCEPTION 'private-return-canary %', NEW."ReturnEvidenceReference";
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_return_commit
                AFTER UPDATE ON "RentalContracts" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (OLD."ReturnedAt" IS NULL AND NEW."ReturnedAt" IS NOT NULL
                    AND NEW."ReturnEvidenceReference" IS NOT NULL)
                EXECUTE FUNCTION reject_return_commit();
            """));
        try
        {
            using var response = await fixture.SendAsync($"/api/landlord/contracts/{id}/sample-return", owner,
                new { evidenceReference = evidence });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            // nextval survives rollback. A failure before commit must not satisfy this test.
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQueryRaw<bool>(
                """SELECT is_called AS "Value" FROM return_commit_attempt""").SingleAsync()));
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(500, error.GetProperty("status").GetInt32());
            Assert.Equal("An unexpected error occurred.", error.GetProperty("title").GetString());
            Assert.False(error.TryGetProperty("detail", out _));
            Assert.DoesNotContain("private-return-canary", error.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(evidence, error.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(id.ToString(), error.GetRawText(), StringComparison.OrdinalIgnoreCase);
            await AssertUnreturnedAsync();
        }
        finally
        {
            await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_return_commit ON "RentalContracts";
                DROP FUNCTION reject_return_commit();
                DROP SEQUENCE return_commit_attempt;
                """));
        }

        async Task RejectAsync(DateTimeOffset? returnedAt, string? reference,
            RentalContractStatus status = RentalContractStatus.AwaitingHandover)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => fixture.QueryAsync(db =>
                db.Set<RentalContractRow>().Where(row => row.RentalRequestId == id)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status)
                        .SetProperty(row => row.ReturnedAt, returnedAt)
                        .SetProperty(row => row.ReturnEvidenceReference, reference))));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("CK_RentalContracts_PhysicalReturn", error.ConstraintName);
        }

        Task<RentalContractRow> ContractAsync() => fixture.QueryAsync(db => db.Set<RentalContractRow>()
            .AsNoTracking().SingleAsync(row => row.RentalRequestId == id));

        async Task<RentalDeposit> DepositAsync() => (await fixture.QueryAsync(db => db.Set<RentalDepositRow>()
            .AsNoTracking().SingleAsync(row => row.RentalRequestId == id))).ToDomain();

        async Task AssertUnreturnedAsync()
        {
            Assert.Equal(contract, await ContractAsync());
            Assert.Equal(deposit, await DepositAsync());
            Assert.False(await fixture.QueryAsync(db => db.Set<NotificationRow>()
                .AnyAsync(row => row.Type == NotificationKind.HandoverChanged && row.TargetId == id)));
            var today = VietnamCalendar.Today(fixture.Clock.Now);
            var hold = await fixture.QueryAsync(db => RentalHolds.NotReturned(RentalHolds.ForTarget(db, target), today)
                .SingleAsync());
            Assert.Equal((contract.StartDate, contract.EndDate), (hold.Start, hold.End));
        }
    }
}
