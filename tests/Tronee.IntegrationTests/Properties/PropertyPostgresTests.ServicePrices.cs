using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Identity;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Cfg02_AnUpcomingServicePriceIsRevisedWithdrawnAndPublishedAgain()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var prices = await UpcomingPrice.CreateAsync(fixture);
        var (now, next) = (prices.Next.AddMonths(-1), prices.Next);
        await prices.AssertHistoryAsync((2_500m, now, next), (3_000m, next, null));

        var revision = new { PricingUnit = "PerMonth", UnitPrice = 90_000m, EffectiveFrom = next, EffectiveTo = next.AddMonths(2) };
        var revised = (await prices.OkAsync("revise", revision)).GetProperty("revised");
        Assert.Equal((90_000m, "PerMonth"), (revised.GetProperty("unitPrice").GetDecimal(), revised.GetProperty("pricingUnit").GetString()));
        Assert.Equal(fixture.Now, revised.GetProperty("publishedAt").GetDateTimeOffset());
        await prices.AssertHistoryAsync((2_500m, now, next), (90_000m, next, next.AddMonths(2)));
        Assert.Equal([ServicePricing.MeterReading, ServicePricing.PerMonth], (await prices.HistoryAsync()).Select(price => price.Method));
        await prices.AssertBillAsync(now, 2_500m);
        await prices.AssertBillAsync(next, 90_000m);
        await prices.AssertBillAsync(next.AddMonths(2));

        // The caller decides what tenants pay from that day. Nothing is guessed.
        await prices.RefusedAsync("withdraw", new { EffectiveFrom = next }, HttpStatusCode.Conflict, "property_service_price_choice_required");
        await prices.RefusedAsync("revise", revision with { UnitPrice = 0m }, HttpStatusCode.BadRequest, "property_invalid_service_price");
        await prices.RefusedAsync("revise", revision with { EffectiveFrom = now }, HttpStatusCode.Conflict, "property_service_price_started");
        await prices.RefusedAsync("withdraw", new { EffectiveFrom = now, ResumePreviousPrice = false }, HttpStatusCode.Conflict, "property_service_price_started");
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        await prices.RefusedAsync("revise", revision, HttpStatusCode.NotFound, "property_not_found", stranger.Token);
        await prices.RefusedAsync("withdraw", new { EffectiveFrom = next, ResumePreviousPrice = true }, HttpStatusCode.NotFound, "property_not_found", stranger.Token);
        await prices.AssertHistoryAsync((2_500m, now, next), (90_000m, next, next.AddMonths(2)));

        // An inactive service can still lose its upcoming price, but cannot get new terms.
        await prices.SetServiceActiveAsync(false);
        await prices.RefusedAsync("revise", revision, HttpStatusCode.BadRequest, "property_invalid_service_price");
        var resumed = await prices.OkAsync("withdraw", new { EffectiveFrom = next, ResumePreviousPrice = true });
        Assert.Equal((90_000m, 2_500m), (resumed.GetProperty("withdrawn").GetProperty("unitPrice").GetDecimal(),
            resumed.GetProperty("resumed").GetProperty("unitPrice").GetDecimal()));
        await prices.AssertHistoryAsync((2_500m, now, null));
        await prices.AssertBillAsync(next, 2_500m);
        await prices.SetServiceActiveAsync(true);
        await prices.RefusedAsync("withdraw", new { EffectiveFrom = next, ResumePreviousPrice = true }, HttpStatusCode.NotFound, "property_service_price_not_found");
        await prices.RefusedAsync("revise", revision, HttpStatusCode.NotFound, "property_service_price_not_found");

        // The same start is free again, also for the choice to stop charging.
        await prices.PublishAsync(3_200m);
        await prices.AssertHistoryAsync((2_500m, now, next), (3_200m, next, null));
        var stopped = await prices.OkAsync("withdraw", new { EffectiveFrom = next, ResumePreviousPrice = false });
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("resumed").ValueKind);
        await prices.AssertHistoryAsync((2_500m, now, next));
        await prices.AssertBillAsync(now, 2_500m);
        await prices.AssertBillAsync(next);
        await prices.PublishAsync(3_300m, closePrevious: false);
        await prices.AssertBillAsync(next, 3_300m);
    }

    [FixtureFact(OptIn)]
    public async Task Cfg02_RevisionAndWithdrawalOfOnePriceAreSerialized()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var prices = await UpcomingPrice.CreateAsync(fixture);
        var (now, next) = (prices.Next.AddMonths(-1), prices.Next);
        var revision = new { PricingUnit = "MeterReading", UnitPrice = 3_100m, EffectiveFrom = next };
        var withdrawal = new { EffectiveFrom = next, ResumePreviousPrice = true };

        var (withdrawn, revisedLate) = await prices.RaceAsync("DELETE FROM \"RentalPropertyServicePrices\"",
            () => prices.SendAsync("withdraw", withdrawal), () => prices.SendAsync("revise", revision));
        Assert.Equal(HttpStatusCode.OK, withdrawn.StatusCode);
        await AuthEndpointsTests.AssertProblemAsync(revisedLate, HttpStatusCode.NotFound, "property_service_price_not_found");
        await prices.AssertHistoryAsync((2_500m, now, null));

        await prices.PublishAsync(3_000m);
        var (revised, withdrawnLate) = await prices.RaceAsync("UPDATE \"RentalPropertyServicePrices\"",
            () => prices.SendAsync("revise", revision), () => prices.SendAsync("withdraw", withdrawal));
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withdrawnLate.StatusCode);
        Assert.Equal(3_100m, (await withdrawnLate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("withdrawn").GetProperty("unitPrice").GetDecimal());
        await prices.AssertHistoryAsync((2_500m, now, null));

        await prices.PublishAsync(3_000m);
        var (first, second) = await prices.RaceAsync("DELETE FROM \"RentalPropertyServicePrices\"",
            () => prices.SendAsync("withdraw", withdrawal), () => prices.SendAsync("withdraw", withdrawal));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await AuthEndpointsTests.AssertProblemAsync(second, HttpStatusCode.NotFound, "property_service_price_not_found");
        await prices.AssertHistoryAsync((2_500m, now, null));
    }

    [FixtureFact(OptIn)]
    public async Task Cfg02_AWithdrawalThatWaitsPastMidnightInVietnamIsRefused()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var prices = await UpcomingPrice.CreateAsync(fixture);
        var (now, next) = (prices.Next.AddMonths(-1), prices.Next);
        var midnight = new DateTimeOffset(next.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        // The first change checks its time before midnight and holds the property. The second one waits for it.
        var (revised, late) = await prices.RaceAsync("UPDATE \"RentalPropertyServicePrices\"",
            () => prices.SendAsync("revise", new { PricingUnit = "MeterReading", UnitPrice = 3_100m, EffectiveFrom = next }),
            () => prices.SendAsync("withdraw", new { EffectiveFrom = next, ResumePreviousPrice = true }),
            () => fixture.Now = midnight);
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
        await AuthEndpointsTests.AssertProblemAsync(late, HttpStatusCode.Conflict, "property_service_price_started");
        await prices.AssertHistoryAsync((2_500m, now, next), (3_100m, next, null));
    }

    /// <summary>A property that charges 2 500 this month and 3 000 from the next one.</summary>
    private sealed class UpcomingPrice(PropertyFixture fixture, Guid propertyId, Guid serviceId, string token)
    {
        private string Route => $"/api/properties/{propertyId}/service-prices/{serviceId}";
        public DateOnly Next { get; } = fixture.NextPriceMonth;

        public static async Task<UpcomingPrice> CreateAsync(PropertyFixture fixture)
        {
            var seeds = await SearchSeeds.CreateAsync(fixture);
            var place = await seeds.AddAsync(new());
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var service = await db.Set<BillingServiceTypeRow>().Select(row => row.Id).SingleAsync();
            var prices = new UpcomingPrice(fixture, place.PropertyId, service, seeds.OwnerToken);
            var current = prices.Next.AddMonths(-1);
            db.Add(new PropertyServicePriceRow
            {
                RentalPropertyId = place.PropertyId,
                ServiceTypeId = service,
                PricingUnit = ServicePricing.MeterReading,
                UnitPrice = 2_500m,
                EffectiveFrom = current,
                Publication = new()
                {
                    RentalPropertyId = place.PropertyId,
                    ServiceTypeId = service,
                    EffectiveFrom = current,
                    PublishedAt = new DateTimeOffset(current.AddDays(-5).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
                }
            });
            await db.SaveChangesAsync();
            await prices.PublishAsync(3_000m);
            return prices;
        }

        public Task<HttpResponseMessage> SendAsync(string command, object body, string? bearer = null) =>
            fixture.SendAsync($"{Route}/{command}", bearer ?? token, body);

        public async Task PublishAsync(decimal unitPrice, bool closePrevious = true)
        {
            using var response = await fixture.SendAsync(Route, token,
                new { PricingUnit = "MeterReading", UnitPrice = unitPrice, EffectiveFrom = Next, ClosePreviousPrice = closePrevious });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        public async Task<JsonElement> OkAsync(string command, object body)
        {
            using var response = await SendAsync(command, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task RefusedAsync(string command, object body, HttpStatusCode status, string code, string? bearer = null)
        {
            using var response = await SendAsync(command, body, bearer);
            await AuthEndpointsTests.AssertProblemAsync(response, status, code);
        }

        /// <summary>Pauses the first command at a statement, inside its transaction, until the second one waits for it.</summary>
        public async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RaceAsync(string pauseAt,
            Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second, Action? whileWaiting = null)
        {
            Task<HttpResponseMessage>? waiting = null;
            fixture.Interceptor.OnCommandExecuting = async (command, _) =>
            {
                if (!command.CommandText.Contains(pauseAt, StringComparison.Ordinal))
                    return;
                fixture.Interceptor.OnCommandExecuting = null;
                waiting = second();
                await fixture.WaitForPostgresLockWaiterAsync(((NpgsqlConnection)command.Connection!).ProcessID);
                whileWaiting?.Invoke();
            };
            var done = await first();
            Assert.NotNull(waiting);
            return (done, await waiting);
        }

        public async Task SetServiceActiveAsync(bool active)
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<BillingServiceTypeRow>().Where(row => row.Id == serviceId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, active));
        }

        public async Task AssertHistoryAsync(params (decimal Price, DateOnly From, DateOnly? To)[] expected)
        {
            var history = await HistoryAsync();
            Assert.Equal(expected, history.Select(price => (price.UnitPriceVnd, price.EffectiveFrom, price.EffectiveToExclusive)));
            await using var scope = fixture.App.Services.CreateAsyncScope();
            Assert.Equal(expected.Length, await scope.ServiceProvider.GetRequiredService<TroneeDbContext>()
                .Set<ServicePricePublicationRow>().CountAsync(row => row.RentalPropertyId == propertyId));
        }

        /// <summary>What the invoice calculation charges for a month, read from the stored history.</summary>
        public async Task AssertBillAsync(DateOnly month, params decimal[] expected)
        {
            var bill = ServicePeriodPrices.Select(propertyId, month,
                new(propertyId, month, expected.Length == 0 ? [] : [serviceId], await HistoryAsync()));
            Assert.Equal(ServicePeriodPriceStatus.Selected, bill.Status);
            Assert.Equal(expected, bill.Prices.Select(price => price.UnitPriceVnd));
        }

        public async Task<ServicePriceVersion[]> HistoryAsync()
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<PropertyServicePriceRow>().AsNoTracking()
                .Include(row => row.Publication).Where(row => row.RentalPropertyId == propertyId).OrderBy(row => row.EffectiveFrom).ToListAsync();
            return [.. rows.Select(row => row.ToDomain())];
        }
    }
}
