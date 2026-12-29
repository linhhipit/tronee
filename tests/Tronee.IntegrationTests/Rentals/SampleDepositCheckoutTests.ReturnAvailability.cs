using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReturnAvailabilityAsync(RentalPostgresFixture fixture, ObservedCheckout sample)
    {
        var id = sample.Key.DepositId;
        var now = fixture.Clock.Now;
        var today = VietnamCalendar.Today(now);
        var request = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id));
        var target = request.Target();
        var room = await fixture.QueryAsync(db => db.Set<RoomRow>().AsNoTracking().SingleAsync(row => row.Id == target.RoomId));
        var period = new RentalPeriod(today, today.AddMonths(1));
        var contract = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
            .SingleAsync(row => row.RentalRequestId == id));
        Assert.NotNull(contract.ReturnedAt);
        Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
        Assert.Equal(RoomStatus.Occupied, await fixture.QueryAsync(db => ListingHolds.RoomStatusAsync(db, now, room, default)));
        Assert.True(await fixture.QueryAsync(db => RentalHolds.HasHandoverConflictAsync(db, target, period, now, default)));
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT ("RentalRequestId" = {id} AND "TransactionId" = {sample.Key.TransactionId}) AS "Value"
            FROM "SampleAccepted" WHERE "RentalRequestId" = {id} OR "TransactionId" = {sample.Key.TransactionId}
            """).SingleAsync()));

        await fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await CompleteHandoverAsync(db);
            Assert.False(await RentalHolds.ForTarget(db, target).AnyAsync());
            Assert.False(await RentalHolds.HasHandoverConflictAsync(db, target, period, now, default));
            Assert.Equal(RoomStatus.Available, await ListingHolds.RoomStatusAsync(db, now, room, default));
            await transaction.RollbackAsync();
            return true;
        });

        await CheckNextAsync(today, RoomStatus.Occupied); // HAND-05
        await CheckNextAsync(today.AddDays(2), RoomStatus.Reserved); // HAND-06
        await CheckNextAsync(today.AddMonths(12), RoomStatus.Available); // HAND-07

        // Simulate the transition once final billing and the deposit proposal are ready.
        async Task CompleteHandoverAsync(TroneeDbContext db) =>
            Assert.Equal(1, await db.Set<RentalContractRow>()
                .Where(row => row.RentalRequestId == id && row.Status == RentalContractStatus.AwaitingHandover &&
                    row.ReturnedAt != null)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingSettlement)));

        Task CheckNextAsync(DateOnly start, RoomStatus expected) => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var nextId = Guid.NewGuid();
            var end = start.AddMonths(3);
            var created = now.AddDays(-2);
            var terms = request.ToDomain(sample.Owner.Id, room.MaxOccupants).Terms with { Period = new(start, end) };
            db.Add(RentalRequestRow.From(new(nextId, target, sample.Tenant.Id, sample.Owner.Id, terms,
                room.MaxOccupants, created, RentalRequestStatus.Accepted)));
            db.Add(new RentalDepositRow
            {
                RentalRequestId = nextId,
                Status = RentalDepositStatus.Held,
                CreatedAt = created,
                UpdatedAt = created,
                PaymentDeadlineAt = created.AddHours(1)
            });
            db.Add(new RentalContractRow
            {
                RentalRequestId = nextId,
                PrimaryTenantUserId = sample.Tenant.Id,
                StartDate = start,
                EndDate = end,
                MonthlyRent = terms.MonthlyRent,
                PaymentDay = request.PaymentDaySnapshot,
                OccupantCount = terms.Occupants,
                Status = start == today ? RentalContractStatus.Active : RentalContractStatus.Signed,
                SigningDeadlineAt = created.AddDays(1),
                CreatedAt = created,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
            await CompleteHandoverAsync(db);

            var hold = await RentalHolds.ForTarget(db, target).SingleAsync();
            Assert.True(hold.IsSigned);
            Assert.Equal((start, end), (hold.Start, hold.End));
            Assert.Equal(expected, await ListingHolds.RoomStatusAsync(db, now, room, default));
            Assert.Equal(RoomStatus.Occupied, await ListingHolds.RoomStatusAsync(db, VietnamCalendar.StartOf(start), room, default));
            if (expected == RoomStatus.Available)
            {
                // The gap fits a full rental. Moving it one day later crosses the exclusive boundary.
                var committed = new RentalPeriod(hold.Start, hold.End);
                Assert.False(new RentalPeriod(today, start).Overlaps(committed));
                Assert.True(new RentalPeriod(today.AddDays(1), start.AddDays(1)).Overlaps(committed));
                Assert.False(new RentalPeriod(end, end.AddMonths(1)).Overlaps(committed));
            }

            await transaction.RollbackAsync();
            Assert.False(await db.Set<RentalRequestRow>().AnyAsync(row => row.Id == nextId));
            return nextId;
        });
    }
}
