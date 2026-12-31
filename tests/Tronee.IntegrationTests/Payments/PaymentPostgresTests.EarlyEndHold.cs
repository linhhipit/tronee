using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task Hand04_EarlyEndBlocksNewDepositOpeningAtMidnight() =>
        CheckEarlyEndHoldAsync(existing: false);

    [FixtureFact(OptIn)]
    public Task Hand04_EarlyEndBlocksReplayAtMidnightAndPreservesOpening() =>
        CheckEarlyEndHoldAsync(existing: true);

    private static async Task CheckEarlyEndHoldAsync(bool existing)
    {
        var gate = new DepositGate();
        await using var fixture = await StartEarlyDepositAsync(gate);
        var (next, _) = await PendingDepositAsync(fixture);
        var previous = await fixture.AccountAsync();
        var previousId = Guid.NewGuid();
        var midnight = VietnamCalendar.StartOf(fixture.Start);
        fixture.Clock.Now = midnight.AddMinutes(-1);

        // Seed the result of Q16. Only the contract ends early, and handover is still outstanding.
        await next.RunAsync(async db =>
        {
            var request = await db.Set<RentalRequestRow>().SingleAsync(row => row.Id == next.Rental);
            var end = request.DesiredStartDate;
            var start = end.AddMonths(-3);
            var created = midnight.AddDays(-100);
            db.Add(RentalRequestRow.From(new(previousId, request.Target(), previous.Id, next.Landlord,
                new(new(start, end.AddMonths(1)), request.ExpectedOccupantCount, request.MonthlyRentSnapshot,
                    request.DepositAmountSnapshot, request.PaymentDaySnapshot, request.RulesTextSnapshot),
                2, created, RentalRequestStatus.Accepted)));
            db.Add(new RentalDepositRow
            {
                RentalRequestId = previousId,
                Status = RentalDepositStatus.Held,
                CreatedAt = created,
                UpdatedAt = created,
                PaymentDeadlineAt = created.AddHours(24)
            });
            db.Add(new RentalContractRow
            {
                RentalRequestId = previousId,
                PrimaryTenantUserId = previous.Id,
                StartDate = start,
                EndDate = end,
                MonthlyRent = request.MonthlyRentSnapshot,
                PaymentDay = request.PaymentDaySnapshot,
                OccupantCount = request.ExpectedOccupantCount,
                Status = RentalContractStatus.Active,
                SigningDeadlineAt = created.AddDays(1),
                CreatedAt = created,
                UpdatedAt = fixture.Clock.Now
            });
            return await db.SaveChangesAsync();
        });

        Assert.Equal(RentalOutcome.Accepted, (await AcceptDepositAsync(next)).Outcome);
        var deadline = await next.RunAsync(db => db.Set<RentalDepositRow>()
            .Where(row => row.RentalRequestId == next.Rental).Select(row => row.PaymentDeadlineAt).SingleAsync());
        Assert.True(midnight < deadline);
        PaymentRequestRow? prior = null;
        if (existing)
        {
            prior = Assert.IsType<PaymentRequestRow>(await OpenDepositAsync(next));
            Assert.Equal(prior.Id, (await OpenDepositAsync(next))?.Id);
        }

        var result = await next.RunAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var key = $"payment-account:{next.Fund.AccountId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            var holder = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            var started = gate.NextTransaction();
            var opening = OpenDepositAsync(next);
            try
            {
                Assert.True(await WaitingForAsync(next, opening, started, holder));
                fixture.Clock.Now = midnight;
            }
            finally
            {
                await transaction.RollbackAsync();
            }
            return await opening;
        });
        Assert.Null(result);
        await AssertOpeningBlockedAsync();

        // Physical return alone does not release the handover hold.
        const string evidence = "hand04-early-return";
        Assert.Equal(1, await next.RunAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == previousId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Status, RentalContractStatus.AwaitingHandover)
                .SetProperty(row => row.ReturnedAt, midnight)
                .SetProperty(row => row.ReturnEvidenceReference, evidence))));
        await AssertOpeningBlockedAsync();

        // Release only the handover hold and retry at the same instant with the same fund.
        Assert.Equal(1, await next.RunAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == previousId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingSettlement))));
        var opened = Assert.IsType<PaymentRequestRow>(await OpenDepositAsync(next));
        if (prior is not null)
            Assert.Equal((prior.Id, prior.CreatedAt), (opened.Id, opened.CreatedAt));
        Assert.Equal(opened.Id, (await OpenDepositAsync(next))?.Id);
        Assert.Equal(opened.Id, Assert.Single(await DepositOrdersAsync(next)).Id);
        var previousContract = await next.RunAsync(db => db.Set<RentalContractRow>()
            .SingleAsync(row => row.RentalRequestId == previousId));
        Assert.Equal(midnight, previousContract.ReturnedAt);
        Assert.Equal(evidence, previousContract.ReturnEvidenceReference);

        async Task AssertOpeningBlockedAsync()
        {
            Assert.Null(await OpenDepositAsync(next));
            var current = (await DepositOrdersAsync(next)).SingleOrDefault();
            Assert.Equal(prior?.Id, current?.Id);
            Assert.Equal(prior?.CreatedAt, current?.CreatedAt);
            await AssertRentalStateAsync(next, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        }
    }
}
