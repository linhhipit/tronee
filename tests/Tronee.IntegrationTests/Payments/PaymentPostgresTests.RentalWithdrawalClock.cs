using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_CleanBeforeDeadline() => CheckWithdrawalAsync(false, -1, -1);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_CleanAtDeadline() => CheckWithdrawalAsync(false, -1, 0);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_StartAtDeadline() => CheckWithdrawalAsync(false, 0, 0);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_SignalBeforeLimit() => CheckWithdrawalAsync(true, -1, -1);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_SignalAtLimit() => CheckWithdrawalAsync(true, -1, 0);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_StartAtLimit() => CheckWithdrawalAsync(true, 0, 0);

    [FixtureFact(OptIn)]
    public Task RentalWithdrawalClock_SignalAcrossBothDeadlines() => CheckWithdrawalAsync(true, -1, 0, startBeforePayment: true);

    private static async Task CheckWithdrawalAsync(bool signal, int startOffset, int endOffset, bool startBeforePayment = false)
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        if (signal)
            await OpenLimitRequestAsync(rental);
        var payments = await PaymentVersionsAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var deposit = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        var request = await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync());
        var boundary = signal ? deposit.PaymentDeadlineAt.AddHours(2) : deposit.PaymentDeadlineAt;
        var release = boundary.AddMicroseconds(endOffset);
        fixture.Clock.Now = (startBeforePayment ? deposit.PaymentDeadlineAt : boundary).AddMicroseconds(startOffset);

        Task<RentalResult> WithdrawAsync() => fixture.ServiceAsync<RentalRequestService, RentalResult>(
            service => service.WithdrawAsync(rental.Rental, rental.Tenant));

        const string barrier = "SELECT 1 /* rental withdrawal clock */";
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
            fixture.Clock.Now = release;
            await transaction.CommitAsync();
            return fixture.Clock.Now;
        }), WithdrawAsync);
        Assert.Equal(release, race.First);
        var expired = endOffset == 0;
        var blocked = signal && !expired;
        var expected = expired ? RentalOutcome.Expired : blocked ? RentalOutcome.WithdrawalBlocked : RentalOutcome.Cancelled;
        Assert.Equal(expected, race.Second.Outcome);
        await CheckStateAsync();
        var ids = await NoticeIdsAsync(fixture);
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(expected, (await WithdrawAsync()).Outcome);
        await CheckStateAsync();
        Assert.Equal(ids, await NoticeIdsAsync(fixture));

        async Task CheckStateAsync()
        {
            await AssertRentalStateAsync(rental,
                expired ? RentalRequestStatus.Expired : blocked ? RentalRequestStatus.Accepted : RentalRequestStatus.Cancelled,
                expired ? RentalDepositStatus.Expired : blocked ? RentalDepositStatus.PendingPayment : RentalDepositStatus.Cancelled);
            Assert.Equal(blocked ? request.UpdatedAt : release,
                await rental.RunAsync(db => db.Set<RentalRequestRow>().Select(r => r.UpdatedAt).SingleAsync()));
            var current = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
            Assert.Equal(deposit.PaymentDeadlineAt, current.PaymentDeadlineAt);
            Assert.Equal(blocked ? deposit.UpdatedAt : release, current.UpdatedAt);
            Assert.Equal(payments, await PaymentVersionsAsync(fixture));
            Assert.False(await rental.RunAsync(db => db.Set<BankTransactionConflictRow>().AnyAsync()));
            Assert.False(await rental.RunAsync(db => db.Set<RentalContractRow>().AnyAsync()));
            Assert.False(await rental.RunAsync(db => db.Set<ContractSigningSessionRow>().AnyAsync()));
            Assert.Empty(before.Except(await NoticeIdsAsync(fixture)));
            var added = await rental.RunAsync(db => db.Set<NotificationRow>().Where(n => !before.Contains(n.Id)).ToListAsync());
            Assert.Equal(expired ? 2 : blocked ? 0 : 1, added.Count);
            Assert.All(added, n =>
            {
                Assert.Equal(release, n.CreatedAt);
                Assert.Equal(rental.Rental, n.TargetId);
            });
            if (expired)
                Assert.Single(added, n => n.RecipientUserId == rental.Tenant && n.Type == NotificationKind.DepositReconciled);
            if (!blocked)
            {
                var owner = Assert.Single(added, n => n.RecipientUserId == rental.Landlord);
                Assert.Equal(expired ? "Yêu cầu thuê đã hết hạn thanh toán tiền cọc" : "Khách đã rút yêu cầu thuê đã được chấp nhận", owner.Title);
            }
        }
    }
}
