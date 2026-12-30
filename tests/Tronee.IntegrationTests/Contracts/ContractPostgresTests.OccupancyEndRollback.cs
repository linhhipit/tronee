using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task FailedOccupancyClosureCanRetry()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var recipient = await test.Rentals.AccountAsync(verified: false);
        var moveIn = test.Rentals.Start;
        client.DefaultRequestHeaders.Authorization = new("Bearer", tenant);
        using var sent = await client.PostAsJsonAsync($"{Tenants}/{test.Id}/occupancy-invitations",
            new { userId = recipient.Id, moveInDate = moveIn });
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        Assert.True(sent.Headers.CacheControl?.NoStore);

        var invitation = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>());
        var path = $"{Tenants}/occupancy-invitations/{invitation.Id}";
        client.DefaultRequestHeaders.Authorization = new("Bearer", recipient.Token);
        using var confirmed = await client.PostAsync($"{path}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var contract = (await test.ContractAsync())!;
        var open = new ContractOccupant(invitation.Id, test.Id, recipient.Id, moveIn, null, test.Clock.Now);
        Assert.Equal(open, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var initial = Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.OccupantChanged);
        Assert.Equal(open.CreatedAt, initial.CreatedAt);
        Assert.Null(initial.ReadAt);
        test.Clock.Now = test.Clock.Now.AddSeconds(1);
        using var opened = await client.PostAsJsonAsync($"/api/notifications/{initial.Id}/confirm-opened",
            new { hint = new { type = "occupancy", id = invitation.Id } });
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var notices = await test.RowsAsync<NotificationRow>();
        var confirmation = Assert.Single(notices, row => row.Type == NotificationKind.OccupantChanged);
        Assert.Equal(initial.Id, confirmation.Id);
        Assert.Equal(initial.CreatedAt, confirmation.CreatedAt);
        Assert.Equal(test.Clock.Now, confirmation.ReadAt);

        test.GoTo(contract.EndDate.AddDays(1));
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
            CREATE FUNCTION reject_occupancy_closure() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'occupancy closure rollback' USING ERRCODE = 'P6260';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_occupancy_closure
                AFTER INSERT ON "Notifications" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW."Type" = 'OccupantChanged')
                EXECUTE FUNCTION reject_occupancy_closure();
            """));
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => test.ApplyDueAsync());
            Assert.Equal("P6260", error.SqlState);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_occupancy_closure ON "Notifications";
                DROP FUNCTION reject_occupancy_closure();
                """));
        }

        Assert.Equal(invitation, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Equal(contract.Status, (await test.ContractAsync())!.Status);
        Assert.Equal(open, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);

        var retries = await Task.WhenAll(test.ApplyDueAsync(), test.ApplyDueAsync());
        Assert.All(retries, result => Assert.Empty(result));
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await test.ContractAsync())!.Status);
        var closed = open with { MoveOutDate = contract.EndDate };
        Assert.Equal(invitation, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Equal(closed, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var after = await test.RowsAsync<NotificationRow>();
        Assert.Equivalent(confirmation, Assert.Single(after, row => row.Id == confirmation.Id), strict: true);
        var closure = Assert.Single(after, row => row.Type == NotificationKind.OccupantChanged && row.Id != confirmation.Id);
        Assert.Equal(recipient.Id, closure.RecipientUserId);
        Assert.Equal(NotificationWorkspace.Tenant, closure.Workspace);
        Assert.Equal(invitation.Id, closure.TargetId);
        Assert.Equal(test.Clock.Now, closure.CreatedAt);
        Assert.Null(closure.ReadAt);

        test.Clock.Now = test.Clock.Now.AddSeconds(1);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(invitation, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Equal(closed, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        Assert.Equivalent(after, await test.RowsAsync<NotificationRow>(), strict: true);
    }
}
