using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task Hand04_SampleCheckoutForTodayOpensOnlyAfterThePreviousHandover() =>
        CheckHandoverAsync(false, false);

    [FixtureFact(OptIn)]
    public Task Hand04_AccountLockCrossingMidnightBlocksCreation() =>
        CheckHandoverAsync(true, false);

    [FixtureFact(OptIn)]
    public Task Hand04_AccountLockCrossingMidnightPreservesExistingOpening() =>
        CheckHandoverAsync(true, true);

    private static async Task CheckHandoverAsync(bool crossMidnight, bool existing)
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var previous = await fixture.AccountAsync();
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place, startAfterDays: crossMidnight ? -9 : -10);
        using var accepted = await fixture.AcceptAsync(owner, id);
        accepted.EnsureSuccessStatusCode();

        // Seed the missed handover after acceptance so the checkout guard is exercised independently.
        var previousId = Guid.NewGuid();
        await fixture.QueryAsync(async db =>
        {
            var next = await db.Set<RentalRequestRow>().SingleAsync(row => row.Id == id);
            var end = next.DesiredStartDate;
            var start = end.AddMonths(-3);
            var created = fixture.Clock.Now.AddDays(-100);
            db.Add(RentalRequestRow.From(new(previousId, next.Target(), previous.Id, owner.Id,
                new(new(start, end), next.ExpectedOccupantCount, next.MonthlyRentSnapshot,
                    next.DepositAmountSnapshot, next.PaymentDaySnapshot, next.RulesTextSnapshot),
                2, created, RentalRequestStatus.Accepted)));
            db.Add(new RentalDepositRow
            {
                RentalRequestId = previousId,
                Status = RentalDepositStatus.Held,
                CreatedAt = created,
                UpdatedAt = created,
                PaymentDeadlineAt = created.AddHours(1)
            });
            db.Add(new RentalContractRow
            {
                RentalRequestId = previousId,
                PrimaryTenantUserId = previous.Id,
                StartDate = start,
                EndDate = end,
                MonthlyRent = next.MonthlyRentSnapshot,
                PaymentDay = next.PaymentDaySnapshot,
                OccupantCount = next.ExpectedOccupantCount,
                Status = RentalContractStatus.AwaitingHandover,
                SigningDeadlineAt = created.AddDays(1),
                CreatedAt = created,
                UpdatedAt = fixture.Clock.Now
            });
            return await db.SaveChangesAsync();
        });

        var url = $"/api/rental-requests/{id}/deposit/sample-checkout";
        PaymentRequestRow? prior = null;
        if (existing)
        {
            using var first = await fixture.SendAsync(url, tenant.Token, new { });
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            prior = await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().SingleAsync());
        }

        Task<HttpResponseMessage> CheckoutAsync() => fixture.SendAsync(url, tenant.Token, new { });
        async Task<HttpResponseMessage> WaitAcrossMidnightAsync()
        {
            var midnight = VietnamCalendar.StartOf(fixture.Start.AddDays(-9));
            var deposit = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().SingleAsync(row => row.RentalRequestId == id));
            Assert.True(midnight < deposit.PaymentDeadlineAt);
            const string barrier = "SELECT 1 /* checkout waits at midnight */";
            var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var key = $"payment-account:{fund.Account:N}";
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
                await db.Database.ExecuteSqlRawAsync(barrier);
                fixture.Clock.Now = midnight;
                await transaction.CommitAsync();
                return true;
            }), CheckoutAsync);
            return race.Second;
        }

        var response = crossMidnight ? await WaitAcrossMidnightAsync() : await CheckoutAsync();
        await ProblemAsync(response, 409, "rental_sample_checkout_unavailable");
        var pending = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().SingleAsync(row => row.RentalRequestId == id));
        Assert.Equal(RentalDepositStatus.PendingPayment, pending.Status);
        var current = await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().SingleOrDefaultAsync());
        Assert.Equal(prior?.Id, current?.Id);
        Assert.Equal(prior?.CreatedAt, current?.CreatedAt);

        if (!crossMidnight)
        {
            // Physical return alone does not release the hold while still awaiting handover.
            var returnedAt = fixture.Clock.Now;
            Assert.Equal(1, await fixture.QueryAsync(db => db.Set<RentalContractRow>()
                .Where(row => row.RentalRequestId == previousId && row.Status == RentalContractStatus.AwaitingHandover)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.ReturnedAt, returnedAt)
                    .SetProperty(row => row.ReturnEvidenceReference, "fixture/keys-004"))));
            var blocked = await CheckoutAsync();
            await ProblemAsync(blocked, 409, "rental_sample_checkout_unavailable");
            Assert.False(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().AnyAsync()));
        }

        await fixture.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == previousId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingSettlement)));
        using var opened = await fixture.SendAsync(url, tenant.Token, new { });
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var payment = Assert.Single(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
        Assert.Equal(id, payment.RentalDepositId);
        if (prior is not null)
            Assert.Equal((prior.Id, prior.CreatedAt), (payment.Id, payment.CreatedAt));
    }
}
