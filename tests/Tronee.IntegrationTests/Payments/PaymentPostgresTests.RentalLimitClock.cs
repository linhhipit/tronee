using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalLimitClock_ExpiresOnBlockedSweepAtLimit() => CheckRentalLimitClockAsync(advance: true);

    [FixtureFact(OptIn)]
    public Task RentalLimitClock_KeepsHoldWhenReleasedBeforeLimit() => CheckRentalLimitClockAsync(advance: false);

    private static async Task CheckRentalLimitClockAsync(bool advance)
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await OpenLimitRequestAsync(rental);
        Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(rental));
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        var payments = await PaymentVersionsAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);
        fixture.Clock.Now = limit.AddMicroseconds(-1);

        const string barrier = "SELECT 1 /* rental limit clock */";
        var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var locked = await db.Database.SqlQuery<Guid>($"""
                SELECT "RentalRequestId" AS "Value" FROM "RentalDeposits"
                WHERE "RentalRequestId" = {rental.Rental} FOR UPDATE
                """).ToArrayAsync();
            Assert.Equal(rental.Rental, Assert.Single(locked));

            // RaceAsync resumes this command only after pg_blocking_pids identifies this holder.
            await db.Database.ExecuteSqlRawAsync(barrier);
            if (advance)
                fixture.Clock.Now = limit;
            await transaction.CommitAsync();
            return fixture.Clock.Now;
        }), () => fixture.SweepAsync());
        Assert.Equal(advance ? limit : limit.AddMicroseconds(-1), race.First);

        var first = await SnapshotAsync(race.Second);
        var notices = await NoticeIdsAsync(fixture);
        var retry = await SnapshotAsync(await fixture.SweepAsync());
        (int Count, RentalRequestStatus Status, int Added) expected = advance
            ? (1, RentalRequestStatus.Expired, 2)
            : (0, RentalRequestStatus.Accepted, 0);
        Assert.Equal((expected, (0, expected.Status, expected.Added)), (first, retry));
        Assert.Equal(notices, await NoticeIdsAsync(fixture));

        async Task<(int Count, RentalRequestStatus Status, int Added)> SnapshotAsync(int count)
        {
            var status = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().Select(r => r.Status).SingleAsync());
            if (status == RentalRequestStatus.Expired)
            {
                var added = await RentalLimitRace_CheckAsync(rental, request, before);
                if (advance)
                {
                    Assert.Equal(limit, await fixture.QueryAsync(db => db.Set<RentalRequestRow>()
                        .Where(r => r.Id == rental.Rental).Select(r => r.UpdatedAt).SingleAsync()));
                    Assert.Equal(limit, await fixture.QueryAsync(db => db.Set<RentalDepositRow>()
                        .Where(d => d.RentalRequestId == rental.Rental).Select(d => d.UpdatedAt).SingleAsync()));
                    var created = await fixture.QueryAsync(db => db.Set<NotificationRow>()
                        .Where(n => added.Contains(n.Id)).Select(n => n.CreatedAt).ToArrayAsync());
                    Assert.Equal(new[] { limit, limit }, created);
                }
            }
            else
                await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            Assert.Equal(payments, await PaymentVersionsAsync(fixture));
            Assert.False(await fixture.QueryAsync(db => db.Set<RentalContractRow>().AnyAsync()));
            Assert.False(await fixture.QueryAsync(db => db.Set<ContractSigningSessionRow>().AnyAsync()));
            var ids = await NoticeIdsAsync(fixture);
            Assert.Empty(before.Except(ids));
            return (count, status, ids.Length - before.Length);
        }
    }
}
