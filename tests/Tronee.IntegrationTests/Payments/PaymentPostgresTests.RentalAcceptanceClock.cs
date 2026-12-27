using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalAcceptanceClock_CommitLeavesFullDay() => CheckAcceptanceAsync(true, false);

    [FixtureFact(OptIn)]
    public Task RentalAcceptanceClock_RollbackLeavesFullDay() => CheckAcceptanceAsync(false, false);

    [FixtureFact(OptIn)]
    public Task RentalAcceptanceClock_CommitAtVietnamMidnightExpires() => CheckAcceptanceAsync(true, true);

    [FixtureFact(OptIn)]
    public Task RentalAcceptanceClock_RollbackAtVietnamMidnightExpires() => CheckAcceptanceAsync(false, true);

    private static async Task CheckAcceptanceAsync(bool commit, bool expires)
    {
        var gate = new DepositGate();
        await using var fixture = await StartEarlyDepositAsync(gate);
        var (rental, control) = await PendingDepositAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var midnight = new DateTimeOffset(fixture.Start.AddDays(1).ToDateTime(TimeOnly.MinValue),
            TimeSpan.FromHours(7)).ToUniversalTime();
        fixture.Clock.Now = midnight.AddMinutes(-5);
        var decision = expires ? midnight : midnight.AddSeconds(-1);

        var result = await rental.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var writer = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            var report = await new PaymentStore(db).ObserveAsync(ReportedOnly(rental), fixture.Clock, default);
            Assert.Equal(ObservationResult.Recorded, report.Result);
            Assert.Equal(TransferReview.Unmatched, report.Review);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var denied = await fixture.ServiceAsync<RentalRequestService, RentalResult>(service =>
                service.AcceptAsync(rental.Rental, control.Landlord, timeout.Token));
            Assert.Equal(RentalOutcome.ResourceUnavailable, denied.Outcome);
            var started = gate.NextTransaction();
            var accept = AcceptDepositAsync(rental);
            Assert.True(await WaitingForAsync(rental, accept, started, writer));
            await CheckPendingDepositAsync(rental);
            fixture.Clock.Now = decision;
            if (commit)
                await tx.CommitAsync();
            else
                await tx.RollbackAsync();
            return await accept;
        });

        Assert.Equal(commit, await rental.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        Assert.Equal(expires ? RentalOutcome.Expired : RentalOutcome.Accepted, result.Outcome);
        fixture.Clock.Now = decision.AddSeconds(2);
        Assert.Equal(result, await AcceptDepositAsync(rental));
        var request = await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync(r => r.Id == rental.Rental));
        Assert.Equal(expires ? RentalRequestStatus.Expired : RentalRequestStatus.Accepted, request.Status);
        var deposit = await rental.RunAsync(db => db.Set<RentalDepositRow>()
            .SingleOrDefaultAsync(d => d.RentalRequestId == rental.Rental));
        if (expires)
            Assert.Null(deposit);
        else
        {
            Assert.NotNull(deposit);
            Assert.Equal(RentalDepositStatus.PendingPayment, deposit.Status);
            Assert.Equal(decision.AddHours(24), deposit.PaymentDeadlineAt);
            Assert.Equal(decision, deposit.CreatedAt);
            Assert.Equal(decision, deposit.UpdatedAt);
        }
        Assert.Equal(decision, request.UpdatedAt);
        var added = await rental.RunAsync(db => db.Set<NotificationRow>().Where(n => !before.Contains(n.Id)).ToListAsync());
        Assert.Equal(expires ? 1 : 2, added.Count);
        Assert.Single(added, n => n.Type == NotificationKind.RentalResult);
        if (!expires)
            Assert.Single(added, n => n.Type == NotificationKind.DepositDue);
        Assert.All(added, notice =>
        {
            Assert.Equal(rental.Rental, notice.TargetId);
            Assert.Equal(rental.Tenant, notice.RecipientUserId);
            Assert.Equal(decision, notice.CreatedAt);
        });
    }
}
