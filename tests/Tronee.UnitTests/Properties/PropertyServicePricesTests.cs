using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyServicePricesTests
{
    private static readonly PropertyActor Owner = new(Guid.NewGuid(), PropertyActorRole.Landlord);
    private static readonly RoomingProperty Property = new(Guid.NewGuid(), Owner.UserId, PropertyStatus.Published);
    private static readonly BillingServiceType Electricity = new(Guid.NewGuid(), true, "kWh");
    private static readonly BillingServiceType Water = new(Guid.NewGuid(), true, "m3");
    private static readonly DateOnly May = new(2027, 5, 1);
    private static readonly DateOnly June = new(2027, 6, 1);
    private static readonly DateOnly July = new(2027, 7, 1);
    private static readonly DateTimeOffset AprilNotice = new(2027, 4, 25, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Cfg02RejectsOverlapsAndAcceptsAdjacentPeriods()
    {
        var repository = new ServicePriceRepository();
        var clock = new ManualClock(AprilNotice);
        var prices = new PropertyServicePrices(repository, clock);
        var mayPrice = new PublishServicePrice(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, June);
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, mayPrice)).Status);
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod, (await Publish(prices, mayPrice)).Status);

        clock.UtcNow = new(2027, 5, 10, 0, 0, 0, TimeSpan.Zero);
        var junePrice = mayPrice with { EffectiveFrom = June, EffectiveToExclusive = July, UnitPriceVnd = 3_000m };
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, junePrice)).Status);
        Assert.Equal(2_500m, Assert.Single((await prices.GetEffectivePricesAsync(
            Property.Id, June.AddDays(-1), default))!).UnitPriceVnd);
        Assert.Equal(3_000m, Assert.Single((await prices.GetEffectivePricesAsync(Property.Id, June, default))!).UnitPriceVnd);
        Assert.Empty((await prices.GetEffectivePricesAsync(Property.Id, July, default))!);
        Assert.Equal(2, repository.History.Count);
    }

    [Fact]
    public async Task Cfg02RejectsOverlapAtTheOneDayBothPricesWouldCover()
    {
        // Legacy imported row ending on June 2 would overlap a June 1 price for exactly one day.
        var repository = new ServicePriceRepository();
        repository.History.Add(new(Property.Id, Electricity.Id, 2_500m, May, June.AddDays(1), AprilNotice,
            ServicePricing.MeterReading));
        var prices = new PropertyServicePrices(repository, new ManualClock(new(2027, 5, 5, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod,
            (await Publish(prices, new(Electricity.Id, ServicePricing.MeterReading, 3_000m, June, July))).Status);
        Assert.Single(repository.History);
    }

    [Fact]
    public async Task OpenPriceCanOnlyBeReplacedThroughExplicitAtomicClosure()
    {
        var repository = new ServicePriceRepository();
        var clock = new ManualClock(AprilNotice);
        var prices = new PropertyServicePrices(repository, clock);
        var firstPrice = new PublishServicePrice(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, null);
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, firstPrice)).Status);

        clock.UtcNow = new(2027, 5, 25, 0, 0, 0, TimeSpan.Zero);
        var next = firstPrice with { EffectiveFrom = June, UnitPriceVnd = 3_000m };
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod, (await Publish(prices, next)).Status);
        Assert.Null(Assert.Single(repository.History).EffectiveToExclusive);

        var changed = await Publish(prices, next with { ClosePreviousPrice = true });
        Assert.Equal(PropertyServicePriceStatus.Applied, changed.Status);
        Assert.Equal(June, changed.Closed?.EffectiveToExclusive);
        Assert.Equal(2_500m, changed.Closed?.UnitPriceVnd);
        Assert.Equal(AprilNotice, changed.Closed?.PublishedAt);
        Assert.Equal(3_000m, changed.Added?.UnitPriceVnd);
        Assert.Null(changed.Added?.EffectiveToExclusive);

        clock.UtcNow = new(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
        repository.Catalog[Electricity.Id] = Electricity with { IsActive = false };
        Assert.Equal(PropertyServicePriceStatus.Applied,
            (await prices.EndAsync(Owner, Property.Id, Electricity.Id, July, default)).Status);
        Assert.Empty((await prices.GetEffectivePricesAsync(Property.Id, July, default))!);
        var juneSource = await prices.GetBillingSourceAsync(Property.Id, June, default);
        var juneBill = ServicePeriodPrices.Select(Property.Id, June, juneSource);
        Assert.Equal(ServicePeriodPriceStatus.Selected, juneBill.Status);
        Assert.Equal(3_000m, Assert.Single(juneBill.Prices).UnitPriceVnd);
        var mayBill = ServicePeriodPrices.Select(Property.Id, May,
            await prices.GetBillingSourceAsync(Property.Id, May, default));
        Assert.Equal(ServicePeriodPriceStatus.Selected, mayBill.Status);
        Assert.Equal(2_500m, Assert.Single(mayBill.Prices).UnitPriceVnd);
    }

    [Fact]
    public async Task RejectedReplacementDoesNotShortenPreviousPrice()
    {
        var repository = new ServicePriceRepository();
        var notice = new DateTimeOffset(2027, 5, 5, 0, 0, 0, TimeSpan.Zero);
        var previous = new ServicePriceVersion(Property.Id, Electricity.Id, 2_500m, May, null, AprilNotice,
            ServicePricing.MeterReading);
        var existing = new ServicePriceVersion(Property.Id, Electricity.Id, 3_000m, June, July, notice,
            ServicePricing.MeterReading);
        repository.History.AddRange([previous, existing]);
        var prices = new PropertyServicePrices(repository, new ManualClock(notice));

        var rejected = await Publish(prices, new(Electricity.Id, ServicePricing.MeterReading, 3_100m, June, null,
            ClosePreviousPrice: true));
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod, rejected.Status);
        Assert.Null(rejected.Closed);
        Assert.Equal(new[] { previous, existing }, repository.History);
        Assert.Null(await prices.GetEffectivePricesAsync(Property.Id, June, default));
        var billing = ServicePeriodPrices.Select(Property.Id, June,
            await prices.GetBillingSourceAsync(Property.Id, June, default));
        Assert.Equal(ServicePeriodPriceStatus.ConflictingConfiguration, billing.Status);
    }

    [Fact]
    public async Task Cfg03OnlyElectricityReachesBillingAndFreeServiceNeedsConfirmation()
    {
        var repository = new ServicePriceRepository();
        var prices = new PropertyServicePrices(repository, new ManualClock(AprilNotice));
        Assert.Equal(PropertyServicePriceStatus.Applied,
            (await Publish(prices, new(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, null))).Status);
        var result = ServicePeriodPrices.Select(Property.Id, May,
            await prices.GetBillingSourceAsync(Property.Id, May, default));
        Assert.Equal(ServicePeriodPriceStatus.Selected, result.Status);
        Assert.Equal(Electricity.Id, Assert.Single(result.Prices).ServiceTypeId);
        Assert.Empty(result.MissingServiceTypeIds);
        Assert.False(await prices.CanAdvertiseAsFreeAsync(Property.Id, Water.Id, May, false, default));
        Assert.True(await prices.CanAdvertiseAsFreeAsync(Property.Id, Water.Id, May, true, default));
        Assert.False(await prices.CanAdvertiseAsFreeAsync(Property.Id, Electricity.Id, May, true, default));

        var april = new DateOnly(2027, 4, 1);
        var beforePublication = ServicePeriodPrices.Select(Property.Id, april,
            await prices.GetBillingSourceAsync(Property.Id, april, default));
        Assert.Equal(ServicePeriodPriceStatus.Selected, beforePublication.Status);
        Assert.Empty(beforePublication.Prices);

        repository.IsHistoryAvailable = false;
        var unavailable = ServicePeriodPrices.Select(Property.Id, May,
            await prices.GetBillingSourceAsync(Property.Id, May, default));
        Assert.Equal(ServicePeriodPriceStatus.MissingConfiguration, unavailable.Status);
        Assert.False(await prices.CanAdvertiseAsFreeAsync(Property.Id, Water.Id, May, true, default));
    }

    [Fact]
    public async Task CatalogAndPriceMustDescribeAChargeableService()
    {
        var repository = new ServicePriceRepository();
        var internet = new BillingServiceType(Guid.NewGuid(), true, null);
        repository.Catalog.Add(internet.Id, internet);
        var prices = new PropertyServicePrices(repository, new ManualClock(AprilNotice));
        var input = new PublishServicePrice(internet.Id, ServicePricing.MeterReading, 1_200m, May, null);
        Assert.Equal(PropertyServicePriceStatus.InvalidPricingUnit, (await Publish(prices, input)).Status);
        Assert.Equal(PropertyServicePriceStatus.InvalidPricingUnit,
            (await Publish(prices, input with { PricingUnit = (ServicePricing)99 })).Status);
        Assert.Equal(PropertyServicePriceStatus.InvalidServiceType,
            (await Publish(prices, input with { ServiceTypeId = Guid.NewGuid() })).Status);
        Assert.Equal(PropertyServicePriceStatus.InvalidUnitPrice,
            (await Publish(prices, input with { PricingUnit = ServicePricing.PerMonth, UnitPriceVnd = 0m })).Status);
        Assert.Equal(PropertyServicePriceStatus.InvalidUnitPrice,
            (await Publish(prices, input with { PricingUnit = ServicePricing.PerMonth, UnitPriceVnd = 0.001m })).Status);
        Assert.Equal(PropertyServicePriceStatus.Applied,
            (await Publish(prices, input with { PricingUnit = ServicePricing.PerMonth, UnitPriceVnd = 1_200.25m })).Status);
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, input with
        {
            ServiceTypeId = Water.Id,
            PricingUnit = ServicePricing.PerPersonPerMonth
        })).Status);
        repository.Catalog[Electricity.Id] = Electricity with { IsActive = false };
        Assert.Equal(PropertyServicePriceStatus.InvalidServiceType,
            (await Publish(prices, input with { ServiceTypeId = Electricity.Id })).Status);
        var result = ServicePeriodPrices.Select(Property.Id, May,
            await prices.GetBillingSourceAsync(Property.Id, May, default));
        Assert.Equal(ServicePeriodPriceStatus.Selected, result.Status);
        Assert.Contains(result.Prices, row => row.ServiceTypeId == internet.Id &&
            row.Method == ServicePricing.PerMonth && row.UnitPriceVnd == 1_200.25m);
        Assert.Contains(result.Prices, row => row.ServiceTypeId == Water.Id && row.Method == ServicePricing.PerPersonPerMonth);
    }

    [Fact]
    public async Task EffectiveMonthFollowsVietnamCalendarAndRequiresMonthBoundaries()
    {
        var repository = new ServicePriceRepository();
        var utcBoundary = new DateTimeOffset(2027, 4, 30, 17, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(utcBoundary.AddTicks(-1));
        var prices = new PropertyServicePrices(repository, clock);
        var input = new PublishServicePrice(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, null);
        foreach (var invalid in new[]
        {
            input with { EffectiveFrom = May.AddDays(1) },
            input with { EffectiveFrom = June },
            input with { EffectiveToExclusive = May },
            input with { EffectiveToExclusive = June.AddDays(1) }
        })
        {
            Assert.Equal(PropertyServicePriceStatus.InvalidEffectivePeriod, (await Publish(prices, invalid)).Status);
        }

        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, input)).Status);
        clock.UtcNow = utcBoundary;
        Assert.Equal(PropertyServicePriceStatus.InvalidEffectivePeriod, (await Publish(prices, input)).Status);
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices,
            input with { EffectiveFrom = June, ClosePreviousPrice = true })).Status);
        Assert.Equal(utcBoundary, repository.History.Single(row => row.EffectiveFrom == June).PublishedAt);
    }

    [Fact]
    public async Task OnlyApprovedPropertyAndOwnerCanChangeServicePrices()
    {
        var repository = new ServicePriceRepository();
        var prices = new PropertyServicePrices(repository, new ManualClock(AprilNotice));
        var input = new PublishServicePrice(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, null);
        var other = Owner with { UserId = Guid.NewGuid() };
        var admin = Owner with { Role = PropertyActorRole.Admin };

        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable,
            (await prices.PublishAsync(other, Property.Id, input, default)).Status);
        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable,
            (await prices.EndAsync(admin, Property.Id, Electricity.Id, May, default)).Status);
        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable,
            (await prices.PublishAsync(Owner, Guid.NewGuid(), input, default)).Status);
        repository.Target = Property with { Status = PropertyStatus.Pending };
        Assert.Equal(PropertyServicePriceStatus.PropertyIneligible, (await Publish(prices, input)).Status);
        repository.Target = Property with { IsDeleted = true };
        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable, (await Publish(prices, input)).Status);
        Assert.Empty(repository.History);

        repository.Target = Property with { Status = PropertyStatus.Hidden };
        Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, input)).Status);
    }

    [Fact]
    public async Task RevisingAnUpcomingPriceKeepsItsStartAndFollowsThePublicationRules()
    {
        var (repository, clock, prices) = UpcomingJunePrice();
        var before = repository.History.ToArray();
        var input = new ReviseServicePrice(Electricity.Id, June, ServicePricing.PerMonth, 90_000m, July);
        foreach (var (invalid, expected) in new[]
        {
            (input with { UnitPriceVnd = 0m }, PropertyServicePriceStatus.InvalidUnitPrice),
            (input with { PricingUnit = (ServicePricing)99 }, PropertyServicePriceStatus.InvalidPricingUnit),
            (input with { EffectiveToExclusive = June }, PropertyServicePriceStatus.InvalidEffectivePeriod),
            (input with { EffectiveToExclusive = July.AddDays(1) }, PropertyServicePriceStatus.InvalidEffectivePeriod),
            (input with { EffectiveFrom = July }, PropertyServicePriceStatus.PriceNotFound),
            (input with { EffectiveFrom = May }, PropertyServicePriceStatus.AlreadyEffective)
        })
        {
            Assert.Equal(expected, (await prices.ReviseAsync(Owner, Property.Id, invalid, default)).Status);
        }
        repository.Catalog[Electricity.Id] = Electricity with { IsActive = false };
        Assert.Equal(PropertyServicePriceStatus.InvalidServiceType, (await prices.ReviseAsync(Owner, Property.Id, input, default)).Status);
        repository.Catalog[Electricity.Id] = Electricity with { MeterUnit = null };
        Assert.Equal(PropertyServicePriceStatus.InvalidPricingUnit,
            (await prices.ReviseAsync(Owner, Property.Id, input with { PricingUnit = ServicePricing.MeterReading }, default)).Status);
        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable,
            (await prices.ReviseAsync(Owner with { UserId = Guid.NewGuid() }, Property.Id, input, default)).Status);
        Assert.Equal(before, repository.History);

        clock.UtcNow = clock.UtcNow.AddDays(1);
        var change = await prices.ReviseAsync(Owner, Property.Id, input, default);
        Assert.Equal(PropertyServicePriceStatus.Applied, change.Status);
        Assert.Equal(new(Property.Id, Electricity.Id, 90_000m, June, July, clock.UtcNow, ServicePricing.PerMonth), change.Revised);
        Assert.Equal(new[] { before[0], change.Revised! }, repository.History.OrderBy(price => price.EffectiveFrom));
        await AssertBillAsync(prices, May, 2_500m);
        await AssertBillAsync(prices, June, 90_000m);
        await AssertBillAsync(prices, July);
    }

    [Fact]
    public async Task Cfg02ARevisedPriceCannotReachALaterOne()
    {
        var (repository, _, prices) = UpcomingJunePrice();
        // Only imported data can hold a price after the upcoming one.
        repository.History[1] = repository.History[1] with { EffectiveToExclusive = July };
        repository.History.Add(repository.History[1] with { EffectiveFrom = July, EffectiveToExclusive = null });
        var before = repository.History.ToArray();
        var input = new ReviseServicePrice(Electricity.Id, June, ServicePricing.MeterReading, 3_100m, null);
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod, (await prices.ReviseAsync(Owner, Property.Id, input, default)).Status);
        Assert.Equal(PropertyServicePriceStatus.OverlappingPeriod,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, true), default)).Status);
        Assert.Equal(before, repository.History);
        Assert.Equal(PropertyServicePriceStatus.Applied,
            (await prices.ReviseAsync(Owner, Property.Id, input with { EffectiveToExclusive = July }, default)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawingAnUpcomingPriceNeedsAChoiceAboutThePreviousOne(bool resume)
    {
        var (repository, _, prices) = UpcomingJunePrice();
        // An inactive service must not keep an unwanted price alive.
        repository.Catalog[Electricity.Id] = Electricity with { IsActive = false };
        var before = repository.History.ToArray();
        Assert.Equal(PropertyServicePriceStatus.PreviousPriceChoiceRequired,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, null), default)).Status);
        Assert.Equal(PropertyServicePriceStatus.AlreadyEffective,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, May, resume), default)).Status);
        Assert.Equal(PropertyServicePriceStatus.ResourceUnavailable, (await prices.WithdrawAsync(
            Owner with { UserId = Guid.NewGuid() }, Property.Id, new(Electricity.Id, June, resume), default)).Status);
        Assert.Equal(before, repository.History);

        var change = await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, resume), default);
        Assert.Equal((PropertyServicePriceStatus.Applied, before[1]), (change.Status, change.Withdrawn));
        var kept = Assert.Single(repository.History);
        Assert.Equal(before[0] with { EffectiveToExclusive = resume ? null : June }, kept);
        Assert.Equal(resume ? kept : null, change.Resumed);
        await AssertBillAsync(prices, May, 2_500m);
        await AssertBillAsync(prices, June, resume ? [2_500m] : []);
        Assert.Equal(PropertyServicePriceStatus.PriceNotFound,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, resume), default)).Status);
    }

    [Fact]
    public async Task WithdrawingAFirstPriceHasNothingToResume()
    {
        var repository = new ServicePriceRepository();
        var prices = new PropertyServicePrices(repository, new ManualClock(AprilNotice));
        var input = new PublishServicePrice(Electricity.Id, ServicePricing.MeterReading, 2_500m, May, null);
        foreach (var choice in new bool?[] { null, false })
        {
            Assert.Equal(PropertyServicePriceStatus.Applied, (await Publish(prices, input)).Status);
            Assert.Equal(PropertyServicePriceStatus.NoPriceToResume,
                (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, May, true), default)).Status);
            Assert.Single(repository.History);
            Assert.Equal(PropertyServicePriceStatus.Applied,
                (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, May, choice), default)).Status);
            Assert.Empty(repository.History);
        }
    }

    [Fact]
    public async Task AnUpcomingPriceCanChangeOnlyBeforeMidnightInVietnamOnItsFirstDay()
    {
        var (repository, clock, prices) = UpcomingJunePrice();
        var midnight = new DateTimeOffset(2027, 5, 31, 17, 0, 0, TimeSpan.Zero);
        var before = repository.History.ToArray();
        var input = new ReviseServicePrice(Electricity.Id, June, ServicePricing.MeterReading, 3_100m, null);
        clock.UtcNow = midnight;
        Assert.Equal(PropertyServicePriceStatus.AlreadyEffective, (await prices.ReviseAsync(Owner, Property.Id, input, default)).Status);
        Assert.Equal(PropertyServicePriceStatus.AlreadyEffective,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, true), default)).Status);
        Assert.Equal(before, repository.History);

        clock.UtcNow = midnight.AddTicks(-1);
        Assert.Equal(PropertyServicePriceStatus.Applied, (await prices.ReviseAsync(Owner, Property.Id, input, default)).Status);
        await AssertBillAsync(prices, June, 3_100m);
        Assert.Equal(PropertyServicePriceStatus.Applied,
            (await prices.WithdrawAsync(Owner, Property.Id, new(Electricity.Id, June, true), default)).Status);
        await AssertBillAsync(prices, June, 2_500m);
    }

    private static (ServicePriceRepository Repository, ManualClock Clock, PropertyServicePrices Prices) UpcomingJunePrice()
    {
        var repository = new ServicePriceRepository();
        var clock = new ManualClock(new(2027, 5, 10, 0, 0, 0, TimeSpan.Zero));
        repository.History.AddRange([
            new(Property.Id, Electricity.Id, 2_500m, May, June, AprilNotice, ServicePricing.MeterReading),
            new(Property.Id, Electricity.Id, 3_000m, June, null, clock.UtcNow, ServicePricing.MeterReading)]);
        return (repository, clock, new(repository, clock));
    }

    private static async Task AssertBillAsync(PropertyServicePrices prices, DateOnly month, params decimal[] expected)
    {
        var bill = ServicePeriodPrices.Select(Property.Id, month, await prices.GetBillingSourceAsync(Property.Id, month, default));
        Assert.Equal(ServicePeriodPriceStatus.Selected, bill.Status);
        Assert.Equal(expected, bill.Prices.Select(price => price.UnitPriceVnd));
    }

    private static Task<PropertyServicePriceChange> Publish(PropertyServicePrices prices, PublishServicePrice input) =>
        prices.PublishAsync(Owner, Property.Id, input, default);

    private sealed class ManualClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class ServicePriceRepository : IPropertyServicePriceRepository
    {
        public RoomingProperty? Target { get; set; } = Property;
        public Dictionary<Guid, BillingServiceType> Catalog { get; } =
            new() { [Electricity.Id] = Electricity, [Water.Id] = Water };
        public List<ServicePriceVersion> History { get; } = [];
        public bool IsHistoryAvailable { get; set; } = true;

        public Task<PropertyServicePriceChange> UpdateAsync(
            Guid propertyId, Guid serviceTypeId, Func<PropertyServicePriceState, PropertyServicePriceChange> evaluate,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scoped = History.Where(row => row.PropertyId == propertyId && row.ServiceTypeId == serviceTypeId).ToArray();
            var change = evaluate(new(Target, Catalog.GetValueOrDefault(serviceTypeId), scoped));
            if (change.Status == PropertyServicePriceStatus.Applied)
            {
                foreach (var old in new[] { change.Closed, change.Revised, change.Resumed, change.Withdrawn }.OfType<ServicePriceVersion>())
                {
                    History.RemoveAll(row => row.PropertyId == old.PropertyId &&
                        row.ServiceTypeId == old.ServiceTypeId && row.EffectiveFrom == old.EffectiveFrom);
                }

                History.AddRange(new[] { change.Closed, change.Revised, change.Resumed, change.Added }.OfType<ServicePriceVersion>());
            }

            return Task.FromResult(change);
        }

        public Task<IReadOnlyList<ServicePriceVersion>?> ReadHistoryAsync(Guid propertyId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ServicePriceVersion>?>(
                IsHistoryAvailable ? History.Where(row => row.PropertyId == propertyId).ToArray() : null);
        }
    }
}
