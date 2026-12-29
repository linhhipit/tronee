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
    public async Task Hand04_SampleCheckoutForTodayOpensOnlyAfterThePreviousHandover()
    {
        await using var fixture = await StartAsync(new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid()));
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var previous = await fixture.AccountAsync();
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place, startAfterDays: -10);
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
        await ProblemAsync(await fixture.SendAsync(url, tenant.Token, new { }), 409, "rental_sample_checkout_unavailable");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));

        await fixture.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == previousId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingSettlement)));
        using var opened = await fixture.SendAsync(url, tenant.Token, new { });
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var payment = Assert.Single(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
        Assert.Equal(id, payment.RentalDepositId);
    }
}
