using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ClosedSweep_ConflictExpiresAtLimitDuringLongOutage()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await OpenLimitRequestAsync(rental);
        var original = new Transfer(request.ConnectionId, "closed", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await rental.SaveAsync(original);
        var variant = original with { Amount = original.Amount + 1 };
        Assert.Equal(ObservationResult.Conflict, (await rental.SaveAsync(variant)).Result);
        var payments = await PaymentVersionsAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        fixture.Clock.Now = limit.AddMicroseconds(-1);
        Assert.Equal(0, await fixture.SweepAsync());
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(before, await NoticeIdsAsync(fixture));

        fixture.Clock.Now = limit;
        Assert.Equal(1, await fixture.SweepAsync());
        var added = await RentalLimitRace_CheckAsync(rental, request, before);
        fixture.Clock.Now = limit.AddDays(1);
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(added, await RentalLimitRace_CheckAsync(rental, request, before));
        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"BankTransactions\"");
        Assert.Equal(ObservationResult.Conflict, (await rental.SaveAsync(variant)).Result);
        await RetryLimitAsync(rental);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
        Assert.Equal(payments, await PaymentVersionsAsync(fixture));
        Assert.Equal(limit, await LimitAsync(fixture));
        Assert.Equal(added, await RentalLimitRace_CheckAsync(rental, request, before));
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_CleanLateRetryRollsBackBothNotices()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        fixture.Clock.Now = limit;
        await fixture.ExecuteTableAsync("Notifications", """ADD CONSTRAINT sweep_reject CHECK ("Type" <> 'RentalRequested') NOT VALID""");
        Assert.Equal(0, await fixture.SweepAsync());
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
        await fixture.ExecuteTableAsync("Notifications", "DROP CONSTRAINT sweep_reject");
        fixture.Clock.Now = limit.AddDays(1);
        Assert.Equal(1, await fixture.SweepAsync());
        await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
        var after = await NoticeIdsAsync(fixture);
        Assert.Equal(2, after.Except(before).Count());
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(after, await NoticeIdsAsync(fixture));
        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"BankTransactions\"");
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(rental));
        Assert.Equal(limit, await LimitAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_WaitRechecksCommittedHeldDeposit()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = await LimitAsync(fixture);
        const string barrier = "SELECT 1 /* sweep held */";
        var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var count = await db.Set<RentalDepositRow>().Where(d => d.RentalRequestId == rental.Rental)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, RentalDepositStatus.Held));
            await db.Database.ExecuteSqlRawAsync(barrier);
            await transaction.CommitAsync();
            return count;
        }), () => fixture.SweepAsync());
        Assert.Equal((1, 0), race);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.Held);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_WaitCrossesLimitWhileHistoryIsUnavailable()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await OpenLimitRequestAsync(rental);
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);
        fixture.Clock.Now = limit.AddMicroseconds(-1);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        const string barrier = "SELECT 1 /* sweep clock */";
        var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var locked = await db.Database.SqlQuery<Guid>($"""
                SELECT "RentalRequestId" AS "Value" FROM "RentalDeposits"
                WHERE "RentalRequestId" = {rental.Rental} FOR UPDATE
                """).ToArrayAsync();
            await db.Database.ExecuteSqlRawAsync(barrier);
            fixture.Clock.Now = limit;
            await transaction.CommitAsync();
            return Assert.Single(locked);
        }), () => fixture.SweepAsync());
        Assert.Equal((rental.Rental, 1), race);
        await RentalLimitRace_CheckAsync(rental, request, before);
        Assert.Equal(limit, await fixture.QueryAsync(db => db.Set<RentalDepositRow>().Select(d => d.UpdatedAt).SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public Task ClosedSweep_UnmarkedStoreStillReadsHistory() => CheckUnmarkedSweepAsync(required: false);

    [FixtureFact(OptIn)]
    public Task ClosedSweep_RequiredSourceFailureKeepsHold() => CheckUnmarkedSweepAsync(required: true);

    private static async Task CheckUnmarkedSweepAsync(bool required)
    {
        PathIntake? source = null;
        await using var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            services.AddScoped<IDepositPaymentSignals>(sp =>
            {
                var db = sp.GetRequiredService<TroneeDbContext>();
                if (!required)
                    return new DepositPaymentSignals(new PaymentStore(db));

                source = new PathIntake(db, CancellationToken.None, []) { Failure = new IOException() };
                return new DepositPaymentSignals(new PaymentStore(db, source));
            });
        });
        fixture.Clock.Now = new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = await LimitAsync(fixture);
        if (!required)
            await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        Assert.Equal(0, await fixture.SweepAsync());
        if (required)
            Assert.Equal(rental.Rental, Assert.Single(Assert.Single(Assert.IsType<PathIntake>(source).Reads)));
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_InvalidDeadlineKeepsHold()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = await LimitAsync(fixture);
        var invalid = fixture.Clock.Now.AddHours(-3);
        Assert.Equal(1, await fixture.QueryAsync(db => db.Set<RentalDepositRow>()
            .Where(d => d.RentalRequestId == rental.Rental)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.PaymentDeadlineAt, invalid))));
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(RentalRequestStatus.Accepted, await fixture.QueryAsync(db => db.Set<RentalRequestRow>()
            .Select(r => r.Status).SingleAsync()));
        var deposit = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        Assert.Equal(RentalDepositStatus.PendingPayment, deposit.Status);
        Assert.Equal(invalid, deposit.PaymentDeadlineAt);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_ExistingContractPreventsReleaseEvenWithCleanHistory()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        var request = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().SingleAsync());
        var contract = new RentalContractRow
        {
            RentalRequestId = request.Id,
            PrimaryTenantUserId = request.ApplicantUserId,
            StartDate = request.DesiredStartDate,
            EndDate = request.ExpectedEndDate,
            MonthlyRent = request.MonthlyRentSnapshot,
            PaymentDay = request.PaymentDaySnapshot,
            OccupantCount = request.ExpectedOccupantCount,
            Status = RentalContractStatus.Preparing,
            CreatedAt = fixture.Clock.Now,
            UpdatedAt = fixture.Clock.Now
        };
        await fixture.QueryAsync(db =>
        {
            db.Add(contract);
            return db.SaveChangesAsync();
        });
        var limit = await LimitAsync(fixture);
        foreach (var now in new[] { limit.AddHours(-2), limit, limit.AddDays(1) })
        {
            fixture.Clock.Now = now;
            Assert.Equal(0, await fixture.SweepAsync());
            await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            Assert.Equal(before, await NoticeIdsAsync(fixture));
            Assert.Equal(limit, await LimitAsync(fixture));
            Assert.Equal(contract, await fixture.QueryAsync(db => db.Set<RentalContractRow>().SingleAsync()));
            Assert.Equivalent(request, await fixture.QueryAsync(db => db.Set<RentalRequestRow>().SingleAsync()), strict: true);
        }
    }

    [FixtureFact(OptIn)]
    public async Task ClosedSweep_UnreadableContractsCannotFallBackToCleanHistory()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = await LimitAsync(fixture);
        await fixture.ExecuteTableAsync("RentalContracts", "RENAME TO unavailable");
        Assert.Equal(0, await fixture.SweepAsync());
        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"RentalContracts\"");
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
        Assert.Equal(1, await fixture.SweepAsync());
    }
}
