using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_FailedAgreedNoticeRollsBackOnlyTheFinalConfirmationAndAllowsRetry()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        Assert.Empty(await test.ApplyDueAsync());
        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var path = $"/{test.Id}/early-ends";
        var confirm = $"{path}/{terms.ProposalId}/confirm";
        client.DefaultRequestHeaders.Authorization = new("Bearer", tenant);
        using var created = await client.PostAsJsonAsync($"{Tenants}{path}", terms);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        using var first = await client.PostAsync($"{Tenants}{confirm}", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl?.NoStore);
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(test.Clock.Now, pending.TenantConfirmedAt);
        Assert.Null(pending.LandlordConfirmedAt);
        var pendingContract = (await test.ContractAsync())!;
        var pendingVersions = await VersionsAsync();
        var outbox = await OutboxIdsAsync();
        var notices = await test.RowsAsync<NotificationRow>();
        foreach (var kind in new[] { NotificationKind.EarlyEndProposed, NotificationKind.EarlyEndConfirmed })
        {
            var notice = Assert.Single(notices, row => row.Type == kind);
            Assert.Equal(test.Id, notice.TargetId);
            Assert.Equal(test.Landlord.Id, notice.RecipientUserId);
            Assert.Equal(NotificationWorkspace.Landlord, notice.Workspace);
        }
        Assert.DoesNotContain(notices, row => row.Type == NotificationKind.EarlyEndAgreed);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        client.DefaultRequestHeaders.Authorization = new("Bearer", landlord);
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
        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE SEQUENCE early_end_notice_failures;
            CREATE FUNCTION reject_early_end_notice() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'early end notice rollback' USING ERRCODE = 'P6264';
            EXCEPTION WHEN SQLSTATE 'P6264' THEN
                -- Sequence changes survive rollback. An earlier HTTP failure cannot advance this counter.
                PERFORM nextval('early_end_notice_failures');
                RAISE;
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_early_end_notice
                AFTER INSERT ON "Notifications" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."Type" = 'EarlyEndAgreed' AND NEW."Workspace" = 'Landlord')
                EXECUTE FUNCTION reject_early_end_notice();
            """));
        try
        {
            using var failed = await client.PostAsync($"{Landlords}{confirm}", null);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.True(failed.Headers.CacheControl?.NoStore);
            Assert.Equal(1L, await test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<long>("""
                SELECT CASE WHEN is_called THEN last_value ELSE 0 END AS "Value" FROM early_end_notice_failures
                """).SingleAsync()));
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_early_end_notice ON "Notifications";
                DROP FUNCTION reject_early_end_notice();
                DROP SEQUENCE early_end_notice_failures;
                """));
        }

        var rolledBack = (await test.ContractAsync())!;
        Assert.Equal(contract.EndDate, rolledBack.EndDate);
        Assert.Equal(pendingContract, rolledBack);
        Assert.Equal(pendingVersions, await VersionsAsync());
        Assert.Equal(outbox, await OutboxIdsAsync());
        Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        using var retry = await client.PostAsync($"{Landlords}{confirm}", null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(retry.Headers.CacheControl?.NoStore);
        var agreedEndDate = (await test.ContractAsync())!.EndDate;
        Assert.Equal(terms.EndDate, agreedEndDate);
        var agreed = pending with { LandlordConfirmedAt = test.Clock.Now, LandlordConfirmedAtTicks = 0 };
        var decision = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(agreed, decision);
        var agreedVersions = await VersionsAsync();
        Assert.Equal(outbox, await OutboxIdsAsync());
        var after = await test.RowsAsync<NotificationRow>();
        Assert.Equivalent(notices, after.Where(row => row.Type != NotificationKind.EarlyEndAgreed).ToList(), strict: true);
        var results = after.Where(row => row.Type == NotificationKind.EarlyEndAgreed).ToArray();
        Assert.Equal(2, results.Length);
        Assert.All(results, row => Assert.Equal(test.Id, row.TargetId));
        Assert.Equal(test.Tenant.Id, Assert.Single(results, row => row.Workspace == NotificationWorkspace.Tenant).RecipientUserId);
        Assert.Equal(test.Landlord.Id, Assert.Single(results, row => row.Workspace == NotificationWorkspace.Landlord).RecipientUserId);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        using var repeated = await client.PostAsync($"{Landlords}{confirm}", null);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.True(repeated.Headers.CacheControl?.NoStore);
        Assert.Equivalent(after, await test.RowsAsync<NotificationRow>(), strict: true);
        Assert.Equal(decision, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        Assert.Equal(agreedEndDate, (await test.ContractAsync())!.EndDate);
        Assert.Equal(agreedVersions, await VersionsAsync());
        Assert.Equal(outbox, await OutboxIdsAsync());

        Task<Guid[]> OutboxIdsAsync() => test.Rentals.QueryAsync(db =>
            db.Set<OutboxMessage>().OrderBy(row => row.Id).Select(row => row.Id).ToArrayAsync());

        Task<string> VersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT c.xmin::text || '/' || e.xmin::text AS "Value"
            FROM "RentalContracts" c JOIN "ContractEarlyEnds" e ON e."RentalContractId" = c."RentalRequestId"
            """).SingleAsync());
    }
}
