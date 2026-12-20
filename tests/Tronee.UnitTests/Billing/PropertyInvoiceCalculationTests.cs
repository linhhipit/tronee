using Tronee.Api.Features.Billing.Domain;
using static Tronee.UnitTests.Billing.InvoiceCalculationTests;

namespace Tronee.UnitTests.Billing;

public sealed class PropertyInvoiceCalculationTests
{
    private static readonly DateOnly April = new(2027, 4, 1);
    private static readonly DateOnly May = new(2027, 5, 1);
    private static readonly Guid PropertyA = Id(1);
    private static readonly Guid PropertyB = Id(2);
    private static readonly Guid Electricity = Id(3);
    private static readonly Guid Water = Id(4);
    private static readonly Guid Internet = Id(5);
    private static readonly Guid Cleaning = Id(6);
    private static readonly MeterBoundaryScope Boundary = new(PropertyA, Id(7), Electricity, May);

    [Fact]
    public void Bill03UsesOneReadingAtTheBoundaryAndEachMonthsPublishedPrice()
    {
        var old = Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading);
        var current = Price(PropertyA, Electricity, May, 4_000, ServicePricing.MeterReading);
        ServicePriceVersion[] history = [current, old with { EffectiveToExclusive = May }];
        var reading = new MeterBoundaryEvidence(Boundary, Id(8), "120.000000", Id(9));

        var boundary = ServiceMeterBoundary.Match(Boundary, April, reading, reading with { });

        Assert.Equal(MeterBoundaryStatus.Matched, boundary.Status);
        Assert.Same(reading, boundary.Evidence);
        Assert.Equal("120.000000", boundary.BillingReading?.Raw);
        var aprilRoom = Basis(services: [Usage(Electricity, April, new("100"), boundary.BillingReading)]);
        var mayRoom = Basis(services: [Usage(Electricity, May, boundary.BillingReading, new("150"))]);

        var before = Calculate(PropertyA, April, [Electricity], [old], aprilRoom);
        var after = Calculate(PropertyA, May, [Electricity], history, mayRoom);
        var aprilAgain = Calculate(PropertyA, April, [Electricity], history, aprilRoom);

        AssertLine(before, 3_500, new(20, 1), 70_000);
        AssertLine(after, 4_000, new(30, 1), 120_000);
        Assert.Equal(before.TotalVnd, aprilAgain.TotalVnd);
        Assert.Equal(Assert.Single(before.Lines), Assert.Single(aprilAgain.Lines));
    }

    [Fact]
    public void UsesTheSelectedVersionsPricingMethodForTheSameService()
    {
        var monthly = Price(PropertyA, Water, April, 100_000, ServicePricing.PerMonth) with { EffectiveToExclusive = May };
        var metered = Price(PropertyA, Water, May, 15_000, ServicePricing.MeterReading);
        ServicePriceVersion[] history = [monthly, metered];

        var fixedCharge = Basis(services: [Usage(Water, April)]);
        AssertLine(Calculate(PropertyA, April, [Water], history, fixedCharge), 100_000, new(1, 1), 100_000);

        var measured = Basis(services: [Usage(Water, May, new("10"), new("12"))]);
        AssertLine(Calculate(PropertyA, May, [Water], history, measured), 15_000, new(2, 1), 30_000);
        AssertBlocked(Calculate(PropertyA, May, [Water], history, Basis(services: [Usage(Water, May)])),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, Water.ToString("D"));
    }

    [Fact]
    public void D57119UsesDistinctConfigurationsForTheTwoProperties()
    {
        var a = new ServicePeriodPriceSource(PropertyA, April, [Electricity, Internet, Cleaning],
        [
            Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading),
            Price(PropertyA, Internet, April, 100_000, ServicePricing.PerMonth),
            Price(PropertyA, Cleaning, April, 50_000, ServicePricing.PerMonth)
        ]);
        var b = new ServicePeriodPriceSource(PropertyB, April, [Electricity, Water, Cleaning],
        [
            Price(PropertyB, Electricity, April, 4_000, ServicePricing.MeterReading),
            Price(PropertyB, Water, April, 15_000, ServicePricing.MeterReading),
            Price(PropertyB, Cleaning, April, 30_000, ServicePricing.PerPersonPerMonth)
        ]);
        var room = Basis(services:
        [
            Usage(Electricity, April, new("100"), new("120")),
            Usage(Water, April, new("10"), new("14")),
            Usage(Internet, April),
            Usage(Cleaning, April) with { Occupants = 2 }
        ], rent: [new("rent", 3_000_000, FullMonth(April))]);

        var aResult = Invoice(room, a);
        var bResult = Invoice(room, b);

        Assert.Equal(3_220_000L, aResult.TotalVnd);
        Assert.DoesNotContain(aResult.Lines, line => line.LineKey == Water.ToString("D"));
        Assert.Equal(3_200_000L, bResult.TotalVnd);
        Assert.DoesNotContain(bResult.Lines, line => line.LineKey == Internet.ToString("D"));
        AssertBlocked(Assert.Single(InvoiceCalculation.CalculateBatch(PropertyB, April, a, [room])).Invoice,
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration);
    }

    [Fact]
    public void D57120AndD57122KeepEligibleRoomsWhenOtherRoomsHaveMissingReadingsOrAConflict()
    {
        var source = new ServicePeriodPriceSource(PropertyA, April, [Electricity],
            [Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading)]);
        var rooms = Enumerable.Range(0, 100).Select(index => Basis($"A-{index:000}",
            services: [Usage(Electricity, April, new("0"), index % 20 == 0 ? null : new("2"))])).ToArray();

        var results = InvoiceCalculation.CalculateBatch(PropertyA, April, source, rooms);

        Assert.Equal(rooms.Select(room => room.RoomKey), results.Select(result => result.RoomKey));
        Assert.Equal(95, results.Count(result => result.Invoice.CalculationAllowsIssuance));
        Assert.All(results.Where(result => result.Invoice.CalculationAllowsIssuance),
            result => AssertLine(result.Invoice, 3_500, new(2, 1), 7_000));
        Assert.Equal(new[] { "A-000", "A-020", "A-040", "A-060", "A-080" },
            results.Where(result => !result.Invoice.CalculationAllowsIssuance).Select(result => result.RoomKey));
        Assert.All(results.Where(result => !result.Invoice.CalculationAllowsIssuance), result =>
            AssertBlocked(result.Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData,
                Electricity.ToString("D")));

        var conflicts = InvoiceCalculation.CalculateBatch(PropertyA, April, source,
            [rooms[1] with { HasSignedPriceConflict = true }, rooms[2]]);
        AssertBlocked(conflicts[0].Invoice, InvoiceCalculationState.PriceConflict, InvoiceIssueCode.PriceConflict);
        AssertLine(conflicts[1].Invoice, 3_500, new(2, 1), 7_000);
    }

    [Theory]
    [InlineData("1000000000000000")]
    [InlineData("120.0000000")]
    public void Bill06RejectsAnOverLimitBoundaryInBothPeriods(string raw)
    {
        var reading = new MeterBoundaryEvidence(Boundary, Id(8), raw, Id(9));
        var boundary = ServiceMeterBoundary.Match(Boundary, April, reading, reading);
        var old = Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading) with { EffectiveToExclusive = May };
        var current = Price(PropertyA, Electricity, May, 4_000, ServicePricing.MeterReading);
        ServicePriceVersion[] history = [old, current];

        Assert.Equal(MeterBoundaryStatus.InvalidReading, boundary.Status);
        var aprilRoom = Basis(services: [Usage(Electricity, April, new("100"), boundary.BillingReading)]);
        var mayRoom = Basis(services: [Usage(Electricity, May, boundary.BillingReading, new("150"))]);

        AssertBlocked(Calculate(PropertyA, April, [Electricity], history, aprilRoom),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, Electricity.ToString("D"));
        AssertBlocked(Calculate(PropertyA, May, [Electricity], history, mayRoom),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, Electricity.ToString("D"));
    }

    [Fact]
    public void Bill04RetainsTheExactVerifiedHistoricalReadingAndAValidZeroTotal()
    {
        const string raw = "1000000000000000.123456700";
        var historical = new MeterBoundaryEvidence(Boundary, Id(8), raw, Id(9), IsVerifiedHistorical: true);
        var boundary = ServiceMeterBoundary.Match(Boundary, April, historical, historical with { });
        var room = Basis(services: [Usage(Electricity, May, boundary.BillingReading, new(raw, IsVerifiedHistorical: true))]);

        Assert.Equal(MeterBoundaryStatus.Matched, boundary.Status);
        Assert.Equal(new MeterReading(raw, IsVerifiedHistorical: true), boundary.BillingReading);
        var result = Calculate(PropertyA, May, [Electricity],
            [Price(PropertyA, Electricity, May, 4_000, ServicePricing.MeterReading)], room);

        Assert.Equal(InvoiceCalculationState.ZeroValid, result.State);
        Assert.True(result.CalculationAllowsIssuance);
        Assert.False(result.PaymentRequired);
        AssertLine(result, 4_000, new(0, 1), 0);
    }

    [Fact]
    public void D57125KeepsExactServiceAndRentAmountsUntilTheFinalTotal()
    {
        var room = Basis(rent: [new("rent", 1, Days(April, 0, 15))],
            services: [Usage(Water, April) with { Days = Days(April, 0, 15) }]);

        var result = Calculate(PropertyA, April, [Water],
            [Price(PropertyA, Water, April, 1, ServicePricing.PerMonth)], room);

        Assert.Equal(new ExactNumber(1, 1), result.ExactTotal);
        Assert.Equal(1L, result.TotalVnd);
        Assert.All(result.Lines, line => Assert.Equal(new ExactNumber(1, 2), line.ExactAmount));
        Assert.Equal(Water.ToString("D"), Assert.Single(result.Lines, line => line.DisplayVnd == 1).LineKey);
    }

    [Fact]
    public void DistinguishesMissingConfigurationFromAnIntentionallyEmptySchedule()
    {
        var room = Basis(rent: [new("rent", 100_000, FullMonth(April))]);
        var unsupported = Price(PropertyA, Water, April, 15_000, (ServicePricing)99);

        Assert.Equal(100_000L, Calculate(PropertyA, April, [], [], room).TotalVnd);
        AssertBlocked(Calculate(PropertyA, April, [Water], [], room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingServicePrices, Water.ToString("D"));
        var included = room with { ServicesIncludedInRent = [Water.ToString("D")] };
        AssertLine(Calculate(PropertyA, April, [Water], [], included), 100_000, new(1, 1), 100_000);
        AssertBlocked(Calculate(PropertyA, April, [Water], [unsupported], room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration);
    }

    [Fact]
    public void D57120MissingActivePriceBlocksOnlyObligationsThatNeedIt()
    {
        var source = new ServicePeriodPriceSource(PropertyA, April, [Electricity, Water],
        [
            Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading),
            Price(PropertyA, Water, May, 15_000, ServicePricing.MeterReading)
        ]);
        var electricity = Usage(Electricity, April, new("10"), new("14"));
        var included = Basis("A", rent: [new("rent", 100_000, FullMonth(April))], services: [electricity])
            with
        { ServicesIncludedInRent = [Water.ToString("D")] };
        var separate = included with { RoomKey = "B", ServicesIncludedInRent = null };
        var conflict = included with { RoomKey = "C", HasSignedPriceConflict = true };

        var results = InvoiceCalculation.CalculateBatch(PropertyA, April, source, [included, separate, conflict]);

        Assert.Equal(new[] { "A", "B", "C" }, results.Select(result => result.RoomKey));
        Assert.Equal(InvoiceCalculationState.Ready, results[0].Invoice.State);
        Assert.Equal(114_000L, results[0].Invoice.TotalVnd);
        Assert.Equal(2, results[0].Invoice.Lines.Count);
        Assert.DoesNotContain(results[0].Invoice.Lines, line => line.LineKey == Water.ToString("D"));
        AssertBlocked(results[1].Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingServicePrices,
            Water.ToString("D"));
        AssertBlocked(results[2].Invoice, InvoiceCalculationState.PriceConflict, InvoiceIssueCode.PriceConflict);
    }

    [Fact]
    public void EnforcesTheUpperNumeric14Point2PriceThroughThePropertyEntryPoint()
    {
        var room = Basis(services: [Usage(Water, April)]);
        const decimal maximum = 999_999_999_999.99m;
        var maximumPrice = Price(PropertyA, Water, April, maximum, ServicePricing.PerMonth);
        var outOfStorageRange = Calculate(PropertyA, April, [Water], [maximumPrice], room);
        AssertBlocked(outOfStorageRange, InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.OutOfRange,
            Water.ToString("D"));

        var accepted = Calculate(PropertyA, April, [Water], [maximumPrice], Basis(services:
            [Usage(Water, April) with { Days = Days(April, 0, 15) }]));
        Assert.Equal(InvoiceCalculationState.Ready, accepted.State);
        Assert.Equal(new ExactNumber(99_999_999_999_999, 200), accepted.ExactTotal);
        Assert.Equal(500_000_000_000L, accepted.TotalVnd);
        Assert.Equal(maximum, Assert.Single(accepted.Lines).UnitPriceVnd);

        var price = Price(PropertyA, Water, April, 1_000_000_000_000, ServicePricing.PerMonth);

        AssertBlocked(Calculate(PropertyA, April, [Water], [price], room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration);
    }

    [Fact]
    public void D57125KeepsFractionalMeterPriceInTheLineSnapshotAndCalculatesExactly()
    {
        var price = Price(PropertyA, Electricity, April, 3_500, ServicePricing.MeterReading)
            with
        { UnitPriceVnd = 3_500.25m };
        var room = Basis(services: [Usage(Electricity, April, new("120.000000"), new("124.000000"))]);

        var result = Calculate(PropertyA, April, [Electricity], [price], room);

        Assert.Equal(InvoiceCalculationState.Ready, result.State);
        Assert.Equal(new ExactNumber(14_001, 1), result.ExactTotal);
        Assert.Equal(14_001L, result.TotalVnd);
        var line = Assert.Single(result.Lines);
        Assert.Equal(3_500.25m, line.UnitPriceVnd);
        Assert.Equal(new ExactNumber(4, 1), line.Quantity);
        Assert.Equal(new ExactNumber(14_001, 1), line.ExactAmount);
        Assert.Equal(14_001L, line.DisplayVnd);
    }

    [Fact]
    public void D57125RoundsFractionalMonthlyAndPerPersonPricesOnlyAfterSumming()
    {
        var halfMonth = Days(April, 0, 15);
        var room = Basis(services:
        [
            Usage(Cleaning, April) with { Days = halfMonth, Occupants = 2 },
            Usage(Water, April) with { Days = halfMonth }
        ]);
        ServicePriceVersion[] prices =
        [
            Price(PropertyA, Cleaning, April, 0.25m, ServicePricing.PerPersonPerMonth),
            Price(PropertyA, Water, April, 0.50m, ServicePricing.PerMonth)
        ];

        var result = Calculate(PropertyA, April, [Cleaning, Water], prices, room);

        Assert.Equal(InvoiceCalculationState.Ready, result.State);
        Assert.Equal(new ExactNumber(1, 2), result.ExactTotal);
        Assert.Equal(1L, result.TotalVnd);
        Assert.Equal(new[] { 0.50m, 0.25m }, result.Lines.Select(line => line.UnitPriceVnd));
        Assert.All(result.Lines, line => Assert.Equal(new ExactNumber(1, 4), line.ExactAmount));
        Assert.Equal(Water.ToString("D"), Assert.Single(result.Lines, line => line.DisplayVnd == 1).LineKey);
    }

    [Fact]
    public void AnIncludedServiceDoesNotBypassSharedSourceValidation()
    {
        var room = Basis(rent: [new("rent", 100_000, FullMonth(April))])
            with
        { ServicesIncludedInRent = [Water.ToString("D")] };
        var price = Price(PropertyA, Water, April, 15_000, ServicePricing.PerMonth);
        var valid = new ServicePeriodPriceSource(PropertyA, April, [Water], [price]);
        ServicePeriodPriceSource?[] unavailable =
        [
            null,
            valid with { ChargedServiceTypeIds = null },
            valid with { History = null },
            valid with { History = [price with { PublishedAt = null }] }
        ];
        ServicePeriodPriceSource[] invalid =
        [
            valid with { PropertyId = PropertyB },
            valid with { BillingMonth = May },
            valid with { History = [price with { PublishedAt = price.PublishedAt!.Value.AddTicks(1) }] },
            valid with { History = [price with { EffectiveToExclusive = April.AddDays(1) }] },
            valid with { History = [price with { Method = (ServicePricing)99 }] },
            valid with { History = [price, price] },
            valid with { ChargedServiceTypeIds = [] }
        ];

        foreach (var source in unavailable)
            AssertBlocked(Assert.Single(InvoiceCalculation.CalculateBatch(PropertyA, April, source, [room])).Invoice,
                InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingServicePrices);
        foreach (var source in invalid)
            AssertBlocked(Assert.Single(InvoiceCalculation.CalculateBatch(PropertyA, April, source, [room])).Invoice,
                InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration);
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private static BillingDays FullMonth(DateOnly month) => new(month, month.AddMonths(1));

    private static ServiceUsage Usage(Guid service, DateOnly month, MeterReading? start = null, MeterReading? end = null) =>
        new(service.ToString("D"), service.ToString("D"), FullMonth(month), StartReading: start, EndReading: end);

    private static ServicePriceVersion Price(Guid property, Guid service, DateOnly month, decimal price, ServicePricing method)
    {
        var startsAt = new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        return new(property, service, price, month, null, startsAt.AddTicks(-1), method);
    }

    private static InvoiceCalculationResult Calculate(
        Guid property, DateOnly month, Guid[] charged, ServicePriceVersion[] history, RoomInvoiceBasis room) =>
        Invoice(room, new(property, month, charged, history));

    private static InvoiceCalculationResult Invoice(RoomInvoiceBasis room, ServicePeriodPriceSource source) =>
        Assert.Single(InvoiceCalculation.CalculateBatch(source.PropertyId, source.BillingMonth, source, [room])).Invoice;

    private static void AssertLine(InvoiceCalculationResult result, decimal unitPrice, ExactNumber quantity, long total)
    {
        Assert.Equal(total, result.TotalVnd);
        Assert.Empty(result.Issues);
        var line = Assert.Single(result.Lines);
        Assert.Equal(unitPrice, line.UnitPriceVnd);
        Assert.Equal(quantity, line.Quantity);
        Assert.Equal(quantity * unitPrice, line.ExactAmount);
        Assert.Equal(total, line.DisplayVnd);
    }
}
