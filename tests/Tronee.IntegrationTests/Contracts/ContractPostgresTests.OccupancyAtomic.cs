using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyHttpRollbackKeepsInvitation()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var recipient = await test.Rentals.AccountAsync();
        var moveIn = test.Rentals.Start;
        client.DefaultRequestHeaders.Authorization = new("Bearer", tenant);
        using var sent = await client.PostAsJsonAsync($"{Tenants}/{test.Id}/occupancy-invitations",
            new { userId = recipient.Id, moveInDate = moveIn });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        Assert.True(sent.Headers.CacheControl?.NoStore);

        var invitation = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>());
        var notices = await test.RowsAsync<NotificationRow>();
        var path = $"{Tenants}/occupancy-invitations/{invitation.Id}";
        client.DefaultRequestHeaders.Authorization = new("Bearer", recipient.Token);

        var contract = (await test.ContractAsync())!;
        var deadline = contract.SigningDeadlineAt!.Value;
        var shifted = deadline.AddHours(1);

        Task<int> SetDeadlineAsync(DateTimeOffset value) =>
            test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.SigningDeadlineAt, value)));

        async Task AssertRejectedAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(contract with { SigningDeadlineAt = shifted }, await test.ContractAsync());
            Assert.Empty(await test.RowsAsync<ContractOccupant>());
            Assert.Equal(invitation, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
            Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        }

        try
        {
            Assert.Equal(1, await SetDeadlineAsync(shifted));
            using var hidden = await client.GetAsync(path);
            await AssertRejectedAsync(hidden);
            using var rejected = await client.PostAsync($"{path}/confirm", null);
            await AssertRejectedAsync(rejected);
        }
        finally
        {
            Assert.Equal(1, await SetDeadlineAsync(deadline));
        }

        Assert.Equal(contract, await test.ContractAsync());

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
            CREATE FUNCTION reject_occupant_notice() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'occupant notice rollback' USING ERRCODE = 'P6259';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_occupant_notice
                AFTER INSERT ON "Notifications" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."Type" = 'OccupantChanged')
                EXECUTE FUNCTION reject_occupant_notice();
            """));
        try
        {
            using var failed = await client.PostAsync($"{path}/confirm", null);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.True(failed.Headers.CacheControl?.NoStore);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_occupant_notice ON "Notifications";
                DROP FUNCTION reject_occupant_notice();
                """));
        }

        Assert.Empty(await test.RowsAsync<ContractOccupant>());
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        Assert.Equal(invitation, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        using var pending = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        Assert.True(pending.Headers.CacheControl?.NoStore);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        using var retry = await client.PostAsync($"{path}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(retry.Headers.CacheControl?.NoStore);
        var body = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(invitation.Id, body.GetProperty("occupancyId").GetGuid());
        var expected = new ContractOccupant(invitation.Id, test.Id, recipient.Id, moveIn, null, test.Clock.Now);
        Assert.Equal(expected, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantChanged);
        Assert.Equal(recipient.Id, notice.RecipientUserId);
        Assert.Equal(NotificationWorkspace.Tenant, notice.Workspace);
        Assert.Equal(invitation.Id, notice.TargetId);
    }
}
