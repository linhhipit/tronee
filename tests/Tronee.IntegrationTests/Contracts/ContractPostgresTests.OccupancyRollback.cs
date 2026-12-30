using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyConfirmationRollsBackAndCanRetry()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var roommate = await test.Rentals.AccountAsync();
        var moveIn = test.Rentals.Start;

        async Task<T> UseAsync<T>(Func<OccupancyService, ValueTask<T>> use)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await use(new OccupancyService(transactions, test.Clock));
        }

        var invitation = await UseAsync(service => service.InviteAsync(test.Id, test.Tenant.Id, roommate.Id, moveIn));
        Assert.NotNull(invitation);
        var original = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>());
        Assert.Equal(invitation.Id, original.Id);

        Task<ContractOccupant?> ConfirmAsync() =>
            UseAsync(service => service.ConfirmAsync(test.Id, invitation.Id, roommate.Id));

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
            CREATE FUNCTION reject_occupant_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'occupant confirmation rollback' USING ERRCODE = 'P6257';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_occupant_commit
                AFTER INSERT ON "ContractOccupants" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION reject_occupant_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ConfirmAsync());
            Assert.Equal("P6257", error.SqlState);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_occupant_commit ON "ContractOccupants";
                DROP FUNCTION reject_occupant_commit();
                """));
        }

        Assert.Equal(original, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Empty(await test.RowsAsync<ContractOccupant>());

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var expected = new ContractOccupant(invitation.Id, test.Id, roommate.Id, moveIn, null, test.Clock.Now);
        Assert.Equal(expected, await ConfirmAsync());
        Assert.Equal(expected, Assert.Single(await test.RowsAsync<ContractOccupant>()));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        Assert.Equal(expected, await ConfirmAsync());
        Assert.Equal(expected, Assert.Single(await test.RowsAsync<ContractOccupant>()));
    }
}
