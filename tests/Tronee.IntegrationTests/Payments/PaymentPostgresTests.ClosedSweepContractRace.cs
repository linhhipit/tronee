using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task ClosedSweep_ContractCommitWhileWaitingKeepsHold() => CheckContractRaceAsync(commit: true);

    [FixtureFact(OptIn)]
    public Task ClosedSweep_ContractRollbackWhileWaitingReleasesOnce() => CheckContractRaceAsync(commit: false);

    private static async Task CheckContractRaceAsync(bool commit)
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var payment = await RentalLimitRace_PrepareAsync(rental);
        var before = await NoticeIdsAsync(fixture);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");

        // Privileged fixture only: a contract before deposit confirmation is inconsistent data.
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<int>? sweep = null;
        int? released = null;
        try
        {
            await fixture.QueryAsync(async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(timeout.Token);
                db.Add(contract);
                Assert.Equal(1, await db.SaveChangesAsync(timeout.Token));
                sweep = fixture.ServiceAsync<RentalExpiry, int>(expiry => expiry.SweepAsync(timeout.Token));

                // The contract FK holds KEY SHARE on the request. Observe the blocker from that same session.
                const string waiting = """
                    SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted
                        AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                    """;
                while (!await db.Database.SqlQueryRaw<bool>(waiting).SingleAsync(timeout.Token))
                {
                    Assert.False(sweep.IsCompleted, "Sweep finished before waiting for the contract writer.");
                    await Task.Delay(10, timeout.Token);
                }

                if (commit)
                    await transaction.CommitAsync(timeout.Token);
                else
                    await transaction.RollbackAsync(timeout.Token);
                return true;
            });
        }
        finally
        {
            // Transaction disposal releases the writer even if observing the wait failed.
            if (sweep is not null)
                released = await sweep;
        }

        Assert.Equal(commit ? 0 : 1, released);
        async Task<Guid[]> CheckStateAsync()
        {
            if (!commit)
                return await RentalLimitRace_CheckAsync(rental, payment, before);

            await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            Assert.Equal(contract, await fixture.QueryAsync(db => db.Set<RentalContractRow>().SingleAsync()));
            Assert.Equal(before, await NoticeIdsAsync(fixture));
            return before;
        }

        var notices = await CheckStateAsync();
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(notices, await CheckStateAsync());
    }
}
