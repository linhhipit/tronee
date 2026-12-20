using System.Globalization;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.UnitTests.Billing;

public sealed class ServicePeriodPricesTests
{
    private static readonly Guid Property = Guid.Parse("00000000-0000-4000-8000-000000000001");
    private static readonly Guid OtherProperty = Guid.Parse("00000000-0000-4000-8000-000000000002");
    private static readonly Guid Power = Guid.Parse("00000000-0000-4000-8000-000000000003");
    private static readonly Guid Water = Guid.Parse("00000000-0000-4000-8000-000000000004");
    private static readonly Guid Internet = Guid.Parse("00000000-0000-4000-8000-000000000005");
    private static readonly DateOnly December = new(2026, 12, 1);
    private static readonly DateOnly January = new(2027, 1, 1);
    private static readonly DateOnly February = new(2027, 2, 1);

    [Fact]
    public void SelectsEitherSideOfYearBoundaryFromTheSameHistory()
    {
        var old = Version(December, 3500, end: January);
        var current = Version(January, 4000);
        ServicePriceVersion[] history = [current, old];

        var january = Select(January, [Power], history);
        var december = Select(December, [Power], history);

        Assert.Equal(ServicePeriodPriceStatus.Selected, january.Status);
        Assert.Equal(current, Assert.Single(january.Prices));
        Assert.Equal(ServicePeriodPriceStatus.Selected, december.Status);
        Assert.Equal(old, Assert.Single(december.Prices));
        Assert.Equal(3500m, old.UnitPriceVnd);
        Assert.Equal(January, old.EffectiveToExclusive);
    }

    [Fact]
    public void DeliversOnePropertyScheduleForEveryRoomAndKeepsOtherPropertiesSeparate()
    {
        // Neither the property owner nor a room identifier is an input to price selection.
        var firstProperty = Version(January, 4000);
        var secondProperty = firstProperty with { PropertyId = OtherProperty, UnitPriceVnd = 4800 };

        var sharedSchedule = Select(January, [Power], [firstProperty]);
        Assert.Equal(firstProperty, Assert.Single(sharedSchedule.Prices));
        Assert.Equal(firstProperty, Assert.Single(Select(January, [Power], [firstProperty]).Prices));
        Assert.Equal(secondProperty, Assert.Single(ServicePeriodPrices.Select(
            OtherProperty, January, new(OtherProperty, January, [Power], [secondProperty])).Prices));

        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration,
            Select(January, [Power], [firstProperty, secondProperty]));
        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration, ServicePeriodPrices.Select(
            Property, January, new(OtherProperty, January, [], [])));
    }

    [Theory]
    [InlineData("2026-11-30T16:59:59.9999999Z", 2026, 12)]
    [InlineData("2026-11-30T17:00:00Z", 2027, 1)]
    [InlineData("2026-12-31T16:59:59.9999999Z", 2027, 1)]
    [InlineData("2026-12-31T17:00:00Z", 2027, 2)]
    [InlineData("2027-01-01T00:30:00+08:00", 2027, 1)]
    public void UsesVietnamCalendarMonthOfActualNotice(string instant, int year, int month)
    {
        var effectiveMonth = new DateOnly(year, month, 1);
        var version = Version(effectiveMonth, 3500) with { PublishedAt = ParseInstant(instant) };

        Assert.Equal(version, Assert.Single(Select(effectiveMonth, [Power], [version]).Prices));
    }

    [Theory]
    [InlineData("2026-11-30T16:59:59Z")]
    [InlineData("2026-12-31T17:00:00Z")]
    [InlineData("2027-01-02T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59Z")]
    public void RefusesNoticeOutsideTheImmediatePriorVietnameseMonth(string instant)
    {
        var version = Version(January, 3500) with { PublishedAt = ParseInstant(instant) };

        AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration, Select(January, [Power], [version]));
    }

    [Fact]
    public void RejectsMidMonthScheduleBoundariesAndAnInvalidRequestedMonth()
    {
        var version = Version(January, 3500);

        AssertRejected(ServicePeriodPriceStatus.InvalidPeriod, Select(January.AddDays(1), [], []));
        AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration,
            Select(January, [Power], [version with { EffectiveFrom = January.AddDays(1) }]));
        AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration,
            Select(January, [Power], [version with { EffectiveToExclusive = January.AddDays(1) }]));
        AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration,
            Select(January, [Power], [version with { EffectiveToExclusive = January }]));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(1_000_000_000_000L)]
    [InlineData(1_000_000_000_000_000L)]
    public void RejectsUnitPriceOutsidePositiveNumeric14Point2Range(long price)
    {
        AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration,
            Select(January, [Power], [Version(January, price)]));
    }

    [Fact]
    public void KeepsBothNumeric14Point2BoundariesAndRejectsAdditionalFractionalDigits()
    {
        foreach (var price in new[] { 0.01m, 1.2300m, 999_999_999_999.99m })
        {
            var version = Version(January, price);
            var selection = Select(January, [Power], [version]);

            Assert.Equal(ServicePeriodPriceStatus.Selected, selection.Status);
            Assert.Equal(price, Assert.Single(selection.Prices).UnitPriceVnd);
        }

        foreach (var price in new[] { 0.001m, 3_500.251m, 999_999_999_999.991m })
            AssertRejected(ServicePeriodPriceStatus.InvalidConfiguration,
                Select(January, [Power], [Version(January, price)]));
    }

    [Fact]
    public void SeparatesExplicitlyUnconfiguredFromUnavailableOrIncompleteSource()
    {
        var expired = Version(December, 3500, January);
        var future = Version(February, 4500);
        var unconfigured = Select(January, [], [expired, future]);

        Assert.Equal(ServicePeriodPriceStatus.Selected, unconfigured.Status);
        Assert.Empty(unconfigured.Prices);
        Assert.Equal(ServicePeriodPriceStatus.Selected, Select(January, [], []).Status);
        AssertRejected(ServicePeriodPriceStatus.MissingConfiguration, ServicePeriodPrices.Select(Property, January, null));
        AssertRejected(ServicePeriodPriceStatus.MissingConfiguration, Select(January, null, []));
        AssertRejected(ServicePeriodPriceStatus.MissingConfiguration, Select(January, [], null));
        var gap = Select(January, [Power], [expired, future]);
        Assert.Equal(ServicePeriodPriceStatus.MissingActivePrices, gap.Status);
        Assert.Empty(gap.Prices);
        Assert.Equal(Power, Assert.Single(gap.MissingServiceTypeIds));
        AssertRejected(ServicePeriodPriceStatus.MissingConfiguration, Select(January, [Power],
            [Version(January, 3500) with { PublishedAt = null }]));
    }

    [Fact]
    public void LoadedScheduleReturnsValidActiveRowsAndIdentifiesMissingServiceTypes()
    {
        var electric = Version(January, 3500);
        var water = electric with { ServiceTypeId = Water, UnitPriceVnd = 10000 };

        Assert.Equal(new[] { electric, water }, Select(January, [Water, Power], [water, electric]).Prices);
        var partial = Select(January, [Internet, Water, Power], [electric]);
        Assert.Equal(ServicePeriodPriceStatus.MissingActivePrices, partial.Status);
        Assert.Equal(electric, Assert.Single(partial.Prices));
        Assert.Equal(new[] { Water, Internet }, partial.MissingServiceTypeIds);
        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration, Select(January, [], [electric]));
        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration, Select(January, [Power, Power], [electric]));
        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration,
            ServicePeriodPrices.Select(Property, January, new(Property, February, [Power], [electric])));
    }

    [Fact]
    public void RejectsOverlappingOrDuplicateVersionsEvenWhenPriceIsEqual()
    {
        var past = Version(December, 3500);
        var current = Version(January, 3500);

        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration, Select(January, [Power], [past, current]));
        AssertRejected(ServicePeriodPriceStatus.ConflictingConfiguration, Select(January, [Power], [current, current]));
    }

    private static ServicePeriodPriceSelection Select(
        DateOnly month, IReadOnlyCollection<Guid>? expected, IReadOnlyList<ServicePriceVersion>? history) =>
        ServicePeriodPrices.Select(Property, month, new(Property, month, expected, history));

    private static ServicePriceVersion Version(DateOnly month, decimal price, DateOnly? end = null)
    {
        var localNotice = month.AddDays(-1).ToDateTime(new TimeOnly(12, 0));
        return new(Property, Power, price, month, end, new DateTimeOffset(localNotice, TimeSpan.FromHours(7)),
            ServicePricing.MeterReading);
    }

    private static DateTimeOffset ParseInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static void AssertRejected(ServicePeriodPriceStatus expected, ServicePeriodPriceSelection result)
    {
        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Prices);
        Assert.Empty(result.MissingServiceTypeIds);
    }
}
