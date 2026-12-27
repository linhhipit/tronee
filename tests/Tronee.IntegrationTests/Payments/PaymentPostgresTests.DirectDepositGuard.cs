using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task DirectDepositGuard_OnlyContractFreeRentalOffersWithdrawal()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var blocked = await AcceptedRentalAsync(fixture, tenant);
        var clear = await AcceptedRentalAsync(fixture, tenant, whole: true);
        await AddPreparingAsync(blocked);
        fixture.Clock.Now = (await LimitAsync(fixture)).AddHours(-2).AddMicroseconds(-1);

        const string path = "/api/rental-requests";
        var page = await fixture.ReadAsync(path + "?status=Accepted", tenant.Token);
        var hints = page.GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("canWithdraw").GetBoolean());
        foreach (var rental in new[] { clear, blocked })
        {
            var detail = await fixture.ReadAsync($"{path}/{rental.Rental}", tenant.Token);
            var allowed = rental.Rental == clear.Rental;
            Assert.Equal((allowed, allowed), (hints[rental.Rental], detail.GetProperty("canWithdraw").GetBoolean()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task DirectDepositGuard_CleanRequestCanWithdrawBeforeDeadline()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        fixture.Clock.Now = (await LimitAsync(fixture)).AddHours(-2).AddMicroseconds(-1);
        using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Cancelled, RentalDepositStatus.Cancelled);
    }

    [FixtureFact(OptIn)]
    public async Task DirectDepositGuard_CleanRequestExpiresOnceAtLimit()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = await LimitAsync(fixture);
        Assert.Equal(RentalOutcome.Expired, (await RetryLimitAsync(rental)).Outcome);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
        var after = await NoticeIdsAsync(fixture);
        Assert.Equal(2, after.Except(before).Count());
        Assert.Equal(RentalOutcome.Expired, (await RetryLimitAsync(rental)).Outcome);
        Assert.Equal(after, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public Task DirectDepositGuard_PreparingBlocksEarlyWithdrawal() =>
        CheckDirectGuardAsync(withdraw: true, early: true);

    [FixtureFact(OptIn)]
    public Task DirectDepositGuard_PreparingBlocksWithdrawalAtLimit() =>
        CheckDirectGuardAsync(withdraw: true);

    [FixtureFact(OptIn)]
    public Task DirectDepositGuard_PreparingBlocksReconciliationAtLimit() =>
        CheckDirectGuardAsync(withdraw: false);

    [FixtureFact(OptIn)]
    public Task DirectDepositGuard_WithdrawalWaitsForHeldAtLimit() =>
        CheckDirectGuardAsync(withdraw: true, waitForHeld: true);

    [FixtureFact(OptIn)]
    public Task DirectDepositGuard_ReconciliationWaitsForHeldAtLimit() =>
        CheckDirectGuardAsync(withdraw: false, waitForHeld: true);

    private static async Task CheckDirectGuardAsync(bool withdraw, bool early = false, bool waitForHeld = false)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var contract = waitForHeld ? null : await AddPreparingAsync(rental);
        var before = await NoticeIdsAsync(fixture);
        var limit = await LimitAsync(fixture);
        fixture.Clock.Now = early ? limit.AddHours(-2).AddMicroseconds(-1) : limit;
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);

        async Task<string> ActAsync()
        {
            if (!withdraw)
                return (await RetryLimitAsync(rental)).Outcome.ToString();

            using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
            if (response.StatusCode != HttpStatusCode.Conflict)
                return response.StatusCode.ToString();
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            return problem.GetProperty("code").GetString()!;
        }

        async Task CheckAsync(string result)
        {
            var expected = waitForHeld ? RentalDepositStatus.Held : RentalDepositStatus.PendingPayment;
            var actual = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
            Assert.Equal((expected, withdraw ? "rental_withdrawal_blocked" : nameof(RentalOutcome.ReconciliationUnavailable)),
                (actual.Status, result));
            await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, expected);
            Assert.Equal(before, await NoticeIdsAsync(fixture));
            Assert.Equal(contract, await rental.RunAsync(db => db.Set<RentalContractRow>().SingleOrDefaultAsync()));
        }

        if (waitForHeld)
        {
            // RaceAsync verifies the writer PID in pg_blocking_pids before allowing commit.
            const string barrier = "SELECT 1 /* direct held */";
            var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var changed = await db.Set<RentalDepositRow>().Where(d => d.RentalRequestId == rental.Rental)
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, RentalDepositStatus.Held));
                await db.Database.ExecuteSqlRawAsync(barrier);
                await transaction.CommitAsync();
                return changed;
            }), ActAsync);
            Assert.Equal(1, race.First);
            await CheckAsync(race.Second);
        }
        else
        {
            await CheckAsync(await ActAsync());
        }
        await CheckAsync(await ActAsync());
    }

    private static async Task<RentalContractRow> AddPreparingAsync(Scenario rental)
    {
        var request = await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync(r => r.Id == rental.Rental));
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
            CreatedAt = rental.Fixture.Clock.Now,
            UpdatedAt = rental.Fixture.Clock.Now
        };
        await rental.Fixture.QueryAsync(db =>
        {
            db.Add(contract);
            return db.SaveChangesAsync();
        });
        return contract;
    }
}
