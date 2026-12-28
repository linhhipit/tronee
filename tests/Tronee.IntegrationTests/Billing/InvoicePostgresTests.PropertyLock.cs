using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public Task IssueAfterRoomMoveLocksTheNewPropertyBeforePricing() => CheckPropertyLockAsync(commit: true);

    [FixtureFact(OptIn)]
    public Task IssueAfterRoomMoveRollbackKeepsOnlyTheOriginalPropertyLocked() => CheckPropertyLockAsync(commit: false);

    private static async Task CheckPropertyLockAsync(bool commit)
    {
        await using var test = await StartAsync(Mid);
        var destination = (await test.Rentals.PlaceAsync(test.Landlord)).PropertyId;
        var (room, original) = await test.Rentals.QueryAsync(async db =>
        {
            var request = await db.Set<RentalRequestRow>().SingleAsync(row => row.Id == test.Contract);
            var target = await db.Set<RoomRow>().SingleAsync(row => row.Id == request.RoomId);
            DateOnly from = new(2027, 1, 1);
            db.Add(new PropertyServicePriceRow
            {
                RentalPropertyId = destination,
                ServiceTypeId = test.Power,
                PricingUnit = ServicePricing.MeterReading,
                UnitPrice = 7654,
                EffectiveFrom = from,
                Publication = new()
                {
                    RentalPropertyId = destination,
                    ServiceTypeId = test.Power,
                    EffectiveFrom = from,
                    PublishedAt = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero)
                }
            });
            await db.SaveChangesAsync();
            return (target.Id, target.RentalPropertyId);
        });

        var id = Guid.NewGuid();
        var locked = await test.Rentals.ServiceAsync<IServiceProvider, bool>(async services =>
        {
            var db = services.GetRequiredService<TroneeDbContext>();
            var issuer = (NpgsqlConnection)db.Database.GetDbConnection();
            var source = services.GetRequiredService<NpgsqlDataSource>();
            await using var mover = source.CreateConnection();
            await using var gate = source.CreateConnection();
            await using var probe = source.CreateConnection();
            await db.Database.OpenConnectionAsync();
            await mover.OpenAsync();
            await gate.OpenAsync();
            await probe.OpenAsync();

            // Fixture-only write. The product does not expose a room move here.
            await using var move = await mover.BeginTransactionAsync();
            await using var change = new NpgsqlCommand("""
                UPDATE "Rooms" SET "RentalPropertyId" = $1, "RoomNumber" = '202' WHERE "Id" = $2
                """, mover, move);
            change.Parameters.AddWithValue(destination);
            change.Parameters.AddWithValue(room);
            Assert.Equal(1, await change.ExecuteNonQueryAsync());

            // Stop the issuer after the room wait and before it reads service prices.
            await using var hold = await gate.BeginTransactionAsync();
            await using var requestLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", gate, hold);
            requestLock.Parameters.AddWithValue($"rental-request:{test.Contract:N}");
            await requestLock.ExecuteNonQueryAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var issue = services.GetRequiredService<InvoiceIssuing>().IssueAsync(test.Landlord.Id, id,
                new(test.Contract, April, [new(test.Power, "120", "145.5")], []), timeout.Token);
            bool protectedPrice;
            try
            {
                await WaitForBlockerAsync(probe, issuer.ProcessID, mover.ProcessID, issue, timeout.Token);
                Assert.True(await PropertyLockedAsync(probe, original));
                Assert.False(await PropertyLockedAsync(probe, destination));
                if (commit)
                    await move.CommitAsync();
                else
                    await move.RollbackAsync();

                await WaitForBlockerAsync(probe, issuer.ProcessID, gate.ProcessID, issue, timeout.Token);
                protectedPrice = await PropertyLockedAsync(probe, commit ? destination : original);
                Assert.False(await PropertyLockedAsync(probe, commit ? original : destination),
                    "The property not supplying the electricity price was locked at the rental request lock.");
                await hold.RollbackAsync();
            }
            catch
            {
                // Release both blockers and drain the issuer without replacing the original failure.
                await Record.ExceptionAsync(timeout.CancelAsync);
                await Record.ExceptionAsync(() => mover.CloseAsync());
                await Record.ExceptionAsync(() => gate.CloseAsync());
                await Record.ExceptionAsync(() => issue.WaitAsync(TimeSpan.FromSeconds(35)));
                throw;
            }

            var result = await issue.WaitAsync(TimeSpan.FromSeconds(35));
            Assert.Null(result.Refused);
            Assert.True(result.Issued?.Created);
            return protectedPrice;
        });

        Assert.Equal(id, Assert.Single(await test.RowsAsync<InvoiceRow>()).Id);
        Assert.Equal(id, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()).InvoiceId);
        Assert.Single(await NoticesAsync(test));
        var power = Assert.Single(await test.ItemsAsync(), item => item.ServiceTypeId == test.Power);
        Assert.Equal(commit ? "7654.00" : "4000.00", power.Details.UnitPrice);
        Assert.True(locked, "The property supplying the electricity price was unlocked at the rental request lock.");
    }

    private static async Task WaitForBlockerAsync(NpgsqlConnection probe, int issuer, int blocker, Task issue, CancellationToken token)
    {
        await using var check = new NpgsqlCommand("SELECT $1 = ANY(pg_blocking_pids($2))", probe);
        check.Parameters.AddWithValue(blocker);
        check.Parameters.AddWithValue(issuer);
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!issue.IsCompleted)
        {
            if (await check.ExecuteScalarAsync(token) is true)
                return;
            await poll.WaitForNextTickAsync(token);
        }
        await issue;
        Assert.Fail($"Issuer {issuer} finished before waiting for {blocker}.");
    }

    private static async Task<bool> PropertyLockedAsync(NpgsqlConnection probe, Guid property)
    {
        // FOR UPDATE would also conflict with a foreign key's KEY SHARE.
        await using var check = new NpgsqlCommand("""
            SELECT 1 FROM "RentalProperties" WHERE "Id" = $1 FOR NO KEY UPDATE NOWAIT
            """, probe);
        check.Parameters.AddWithValue(property);
        try
        {
            Assert.Equal(1, await check.ExecuteScalarAsync());
            return false;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return true;
        }
    }
}
