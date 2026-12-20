using System.Numerics;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceCalculationTests
{
    private static readonly DateOnly April = new(2032, 4, 1);
    private const long MaxVnd = 999_999_999_999_999;

    [Theory]
    [InlineData(13, 14, 1L, 1L, 9L, 10L, 1L, 0L, 1L)]
    [InlineData(15, 15, 1L, 3L, 2L, 1L, 2L, 1L, 1L)]
    public void RoundsSplitRentOnceAndKeepsExactTotal(
        int firstDays, int secondDays, long firstRate, long secondRate,
        long numerator, long denominator, long total, long firstDisplay, long secondDisplay)
    {
        var first = new RentSegment("first", firstRate, Days(April, 0, firstDays));
        var second = new RentSegment("second", secondRate, Days(April, firstDays, firstDays + secondDays));

        var invoice = InvoiceCalculation.Calculate(April, [], Basis(rent: [second, first]));

        AssertTotal(invoice, numerator, denominator, total);
        Assert.Equal(firstDisplay, invoice.Lines.Single(line => line.LineKey == "first").DisplayVnd);
        Assert.Equal(secondDisplay, invoice.Lines.Single(line => line.LineKey == "second").DisplayVnd);
    }

    [Theory]
    [InlineData(2031, 2, 28)]
    [InlineData(2032, 2, 29)]
    [InlineData(2032, 4, 30)]
    [InlineData(2032, 12, 31)]
    public void UsesTheActualLocalCalendarMonthAndExcludesTheEndDate(int year, int month, int monthDays)
    {
        var start = new DateOnly(year, month, 1);
        var rent = new RentSegment("rent", 3_000_000, Days(start, 0, 14));
        var invoice = InvoiceCalculation.Calculate(start, [], Basis(rent: [rent]));

        Assert.Equal(new ExactNumber(42_000_000, monthDays), Assert.Single(invoice.Lines).ExactAmount);
        var lastDay = new RentSegment("last", monthDays, new(start.AddDays(monthDays - 1), start.AddMonths(1)));
        AssertTotal(InvoiceCalculation.Calculate(start, [], Basis(rent: [lastDay])), 1, 1, 1);
    }

    [Fact]
    public void KeepsFullMonthRentAtTheHalfDongBoundary()
    {
        const decimal monthlyRent = 3_000_000.50m;
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", monthlyRent, Days(April, 0, 30))]));

        AssertTotal(invoice, 6_000_001, 2, 3_000_001);
        var line = Assert.Single(invoice.Lines);
        Assert.Equal(monthlyRent, line.UnitPriceVnd);
        AssertLine(line, "rent", 6_000_001, 2, 3_000_001);
    }

    [Fact]
    public void RoundsFractionalRentSurchargeAndDeductionOnlyAtTheTotal()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 3_000_000.50m, Days(April, 0, 30))],
            adjustments: [new("surcharge", 0.60m), new("deduction", -0.10m)]));

        AssertTotal(invoice, 3_000_001, 1, 3_000_001);
        Assert.Equal(new[] { -0.10m, 3_000_000.50m, 0.60m }, invoice.Lines.Select(line => line.UnitPriceVnd));
        Assert.Collection(invoice.Lines,
            line => AssertLine(line, "deduction", -1, 10, 0),
            line => AssertLine(line, "rent", 6_000_001, 2, 3_000_000),
            line => AssertLine(line, "surcharge", 3, 5, 1));
    }

    [Fact]
    public void ProratesFractionalRentWithoutQuantizingTheExactAmountToCents()
    {
        var march = new DateOnly(2032, 3, 1);
        var invoice = InvoiceCalculation.Calculate(march, [], Basis(
            rent: [new("rent", 31.01m, Days(march, 0, 1))], adjustments: [new("deduction", -0.50m)]));

        AssertTotal(invoice, 1551, 3100, 1);
        AssertLine(invoice.Lines.Single(line => line.Kind == InvoiceLineKind.Rent), "rent", 3101, 3100, 1);
    }

    [Fact]
    public void RejectsOutOfRangeAndSubCentRentAndAdjustmentsAtInput()
    {
        var days = Days(April, 0, 30);
        AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis(rent: [new("rent", 1_000_000_000_000m, days)])),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.OutOfRange, "rent");
        AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis(rent: [new("rent", 1.001m, days)])),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration, "rent");

        foreach (var sign in new[] { 1m, -1m })
        {
            AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis(adjustments: [new("adjustment", sign * 1_000_000_000_000m)])),
                InvoiceCalculationState.Incomplete, InvoiceIssueCode.OutOfRange, "adjustment");
            AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis(adjustments: [new("adjustment", sign * 0.001m)])),
                InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidAdjustment, "adjustment");
        }

        var accepted = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 0.0100m, days)], adjustments: [new("deduction", -0.01m)]));
        AssertTotal(accepted, 0, 1, 0);
        Assert.Equal(decimal.GetBits(0.0100m), decimal.GetBits(accepted.Lines.Single(line => line.LineKey == "rent").UnitPriceVnd));
    }

    [Fact]
    public void ChecksNegativeAllocationAtTheStorageBoundary()
    {
        const decimal maximumRate = 999_999_999_999.99m;
        const decimal offsetRate = 999_999_999_999.01m;
        var days = Days(April, 0, 30);
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", offsetRate, days)], adjustments: [new("deduction", -offsetRate)]));

        AssertTotal(invoice, 0, 1, 0);
        AssertLine(invoice.Lines[0], "deduction", -99_999_999_999_901L, 100, -999_999_999_999L);
        AssertLine(invoice.Lines[1], "rent", 99_999_999_999_901L, 100, 999_999_999_999L);

        var rejected = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 999_999_999_999m, days)],
            adjustments: [new("deduction", -maximumRate), new("surcharge", 1)]));

        AssertBlocked(rejected, InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.OutOfRange, "deduction");
    }

    [Fact]
    public void ReconcilesTheMixedFinalInvoice()
    {
        var march = new DateOnly(2032, 3, 1);
        PropertyServicePrice[] prices =
        [
            new("power", ServicePricing.MeterReading, 3_500),
            new("water", ServicePricing.MeterReading, 15_000),
            new("cleaning", ServicePricing.PerPersonPerMonth, 30_000),
            new("internet", ServicePricing.PerMonth, 100_000)
        ];
        var invoice = InvoiceCalculation.Calculate(march, prices, Basis(
            rent: [new("rent", 3_100_000, Days(march, 0, 1))],
            services:
            [
                new("power", "power", Days(march, 0, 2), StartReading: new("20"), EndReading: new("20.0001")),
                new("water", "water", Days(march, 0, 2), StartReading: new("7"), EndReading: new("7.00001")),
                new("cleaning", "perPerson", Days(march, 0, 2), Occupants: 3),
                new("internet", "fixed", Days(march, 0, 2))
            ],
            adjustments: [new("surcharge", 10), new("deduction", -9)]));

        AssertTotal(invoice, 6_960_093, 62, 112_260);
        Assert.Equal("FINAL_V1", invoice.CalculationVersion);
        Assert.True(invoice.PaymentRequired);
        Assert.Collection(invoice.Lines,
            line => AssertLine(line, "deduction", -9, 1, -9),
            line => AssertLine(line, "fixed", 200_000, 31, 6_452),
            line => AssertLine(line, "perPerson", 180_000, 31, 5_807),
            line => AssertLine(line, "power", 7, 20, 0),
            line => AssertLine(line, "rent", 100_000, 1, 100_000),
            line => AssertLine(line, "surcharge", 10, 1, 10),
            line => AssertLine(line, "water", 3, 20, 0));
    }

    [Fact]
    public void KeepsRepeatingThirdsAndBreaksDisplayTiesByOrdinalKey()
    {
        RentSegment[] rent =
        [
            new("B", 1, Days(April, 0, 10)),
            new("a", 1, Days(April, 10, 20)),
            new("C", 1, Days(April, 20, 30))
        ];
        foreach (var order in new[] { rent, rent.Reverse().ToArray() })
        {
            var invoice = InvoiceCalculation.Calculate(April, [], Basis(rent: order));

            AssertTotal(invoice, 1, 1, 1);
            Assert.Collection(invoice.Lines,
                line => AssertLine(line, "B", 1, 3, 1),
                line => AssertLine(line, "C", 1, 3, 0),
                line => AssertLine(line, "a", 1, 3, 0));
        }
    }

    [Fact]
    public void EmptyDraftMissingBasisAndValidZeroHaveDistinctOutcomes()
    {
        AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis()),
            InvoiceCalculationState.Empty, InvoiceIssueCode.Empty);
        AssertBlocked(InvoiceCalculation.Calculate(April, null, Basis()),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingServicePrices);
        AssertBlocked(MeterInvoice(new("7"), null),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, "meter");

        var zero = MeterInvoice(new("7"), new("7.000000"));
        AssertTotal(zero, 0, 1, 0);
        Assert.Equal(InvoiceCalculationState.ZeroValid, zero.State);
        Assert.False(zero.PaymentRequired);
        AssertLine(Assert.Single(zero.Lines), "meter", 0, 1, 0);
    }

    [Fact]
    public void SignedDeductionCanOffsetRentAndStillLeaveAValidInvoice()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 15, Days(April, 0, 30))], adjustments: [new("deduction", -15)]));

        AssertTotal(invoice, 0, 1, 0);
        Assert.Equal(InvoiceCalculationState.ZeroValid, invoice.State);
        Assert.False(invoice.PaymentRequired);
        Assert.Equal(2, invoice.Lines.Count);
    }

    [Fact]
    public void BlocksANegativeExactTotalThatWouldRoundToZero()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 1, Days(April, 0, 29))], adjustments: [new("deduction", -1)]));

        AssertBlocked(invoice, InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.NegativeTotal);
    }

    [Fact]
    public void APositiveExactTotalCanRoundToAValidZero()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(rent: [new("rent", 1, Days(April, 0, 14))]));

        AssertTotal(invoice, 7, 15, 0);
        Assert.Equal(InvoiceCalculationState.ZeroValid, invoice.State);
        Assert.False(invoice.PaymentRequired);
    }

    [Fact]
    public void ChecksStoredLineAfterAllocatingFromTheExactTotal()
    {
        AssertTotal(MeterInvoice(new("0"), new("999999999999.499999"), 1),
            BigInteger.Parse("999999999999499999"), 1_000_000, 999_999_999_999L);
        AssertBlocked(MeterInvoice(new("0"), new("999999999999.500000"), 1),
            InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.OutOfRange, "meter");
    }

    [Fact]
    public void RejectsAnOutOfRangeStoredLineEvenWhenTheDocumentTotalFits()
    {
        var invoice = InvoiceCalculation.Calculate(April, MeterPrices(2), Basis(
            services: [MeterUsage(new("0"), new("500000000000"))],
            adjustments: [new("discount", -999_999_999_999L)]));

        AssertBlocked(invoice, InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.OutOfRange, "meter");
    }

    [Fact]
    public void AllowsTheSumOfStorableLinesToExceedTheIndividualStorageLimit()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("rent", 999_999_999_999L, Days(April, 0, 30))],
            adjustments: [new("surcharge", 1)]));

        AssertTotal(invoice, 1_000_000_000_000L, 1, 1_000_000_000_000L);
    }

    [Fact]
    public void ChecksTheSeparateMoneyLimitForTheSumOfStorableLines()
    {
        const long lineAmount = 999_999_999_999L;
        var adjustments = Enumerable.Range(0, 1000)
            .Select(index => new InvoiceAdjustment($"adjustment-{index}", lineAmount)).ToList();
        adjustments.Add(new("remainder", 999));
        var room = Basis(adjustments: adjustments);

        AssertTotal(InvoiceCalculation.Calculate(April, [], room), MaxVnd, 1, MaxVnd);
        adjustments[^1] = new("remainder", 1000);
        AssertBlocked(InvoiceCalculation.Calculate(April, [], room),
            InvoiceCalculationState.InvalidTotal, InvoiceIssueCode.OutOfRange);
    }

    [Theory]
    [InlineData(-1, 2, -1)]
    [InlineData(1, 2, 1)]
    [InlineData(-2, 5, 0)]
    [InlineData(2, 5, 0)]
    public void RoundsMidpointsAwayFromZero(int numerator, int denominator, int expected)
    {
        Assert.Equal(new BigInteger(expected), new ExactNumber(numerator, denominator).RoundToWholeVnd());
    }

    [Fact]
    public void BlocksOverlapWithinAnObligationEvenWhenRentKeysDiffer()
    {
        var first = new RentSegment("first", 3_000_000, Days(April, 0, 20));
        var second = new RentSegment("second", 3_000_000, Days(April, 10, 30));

        foreach (var rent in new[] { new[] { first, second }, new[] { second, first } })
        {
            AssertBlocked(InvoiceCalculation.Calculate(April, [], Basis(rent: rent)),
                InvoiceCalculationState.Incomplete, InvoiceIssueCode.OverlappingRent, "second");
        }

        var separate = InvoiceCalculation.CalculateBatch(April, [], [Basis("payer-a", rent: [first]), Basis("payer-b", rent: [second])]);
        Assert.All(separate, result => Assert.Equal(2_000_000L, result.Invoice.TotalVnd));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(29, 31)]
    public void RejectsInvalidRentalIntervals(int start, int end)
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(rent: [new("rent", 1, Days(April, start, end))]));

        AssertBlocked(invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidPeriod, "rent");
    }

    [Fact]
    public void DiagnosesMultipleIndependentInputErrorsOnOneInvoice()
    {
        var invoice = InvoiceCalculation.Calculate(April, [], Basis(
            rent: [new("outside", 1, Days(April, -1, 2)), new("missing", null, Days(April, 0, 1))],
            adjustments: [new(" ", 1), new("zero", 0), new("large", MaxVnd + 1), new("dup", 1), new("dup", -1)]));

        Assert.Equal(InvoiceCalculationState.Incomplete, invoice.State);
        Assert.Null(invoice.TotalVnd);
        Assert.Empty(invoice.Lines);
        Assert.False(invoice.CalculationAllowsIssuance);
        Assert.Equal(6, invoice.Issues.Count);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.InvalidLineKey, " "), invoice.Issues);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.InvalidAdjustment, "zero"), invoice.Issues);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.OutOfRange, "large"), invoice.Issues);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.DuplicateLineKey, "dup"), invoice.Issues);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.InvalidPeriod, "outside"), invoice.Issues);
        Assert.Contains(new InvoiceIssue(InvoiceIssueCode.MissingRequiredData, "missing"), invoice.Issues);
    }

    [Fact]
    public void SharedPricesUseEachRoomsOwnConsumptionAndDoNotDemandFreeWater()
    {
        PropertyServicePrice[] prices = [new("meter", ServicePricing.MeterReading, 3_500), new("internet", ServicePricing.PerMonth, 100_000)];
        var month = Days(April, 0, 30);
        var first = Basis("A", services: [MeterUsage(new("0"), new("2")), new("internet", "internet", month)]);
        var second = Basis("B", services: [MeterUsage(new("7"), new("12")), new("internet", "internet", month)]);
        var result = InvoiceCalculation.CalculateBatch(April, prices, [first, second]);

        Assert.Collection(result,
            room => { Assert.Equal("A", room.RoomKey); AssertTotal(room.Invoice, 107_000, 1, 107_000); },
            room => { Assert.Equal("B", room.RoomKey); AssertTotal(room.Invoice, 117_500, 1, 117_500); });
        Assert.All(result, room => Assert.Equal(2, room.Invoice.Lines.Count));
        var nextProperty = InvoiceCalculation.Calculate(April, MeterPrices(4_000), first with
        {
            Services = [MeterUsage(new("0"), new("2"))]
        });
        AssertTotal(nextProperty, 8_000, 1, 8_000);
    }

    [Fact]
    public void KeepsNinetyFiveValidRoomsWhenFiveReadingsAreMissingOrInvalid()
    {
        var rooms = Enumerable.Range(0, 100).Select(index => Basis($"room-{index}", services:
        [
            MeterUsage(new("0"), index switch
            {
                0 => null,
                1 => new("9999999999999999"),
                2 => new("0.0000000"),
                3 => new("2\n"),
                4 => new("-1"),
                _ => new("2")
            })
        ])).ToArray();

        var results = InvoiceCalculation.CalculateBatch(April, MeterPrices(), rooms);

        Assert.Equal(rooms.Select(room => room.RoomKey), results.Select(room => room.RoomKey));
        Assert.Equal(95, results.Count(result => result.Invoice.CalculationAllowsIssuance));
        AssertBlocked(results[0].Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, "meter");
        Assert.All(results.Skip(1).Take(4), result =>
            AssertBlocked(result.Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter"));
        Assert.All(results.Skip(5), result => AssertTotal(result.Invoice, 7_000, 1, 7_000));
    }

    [Fact]
    public void AConfiguredServiceWithMissingOrBrokenDataBlocksEvenWhenThereIsRent()
    {
        var room = Basis(rent: [new("rent", 1_000_000, Days(April, 0, 30))]);
        AssertBlocked(InvoiceCalculation.Calculate(April, MeterPrices(), room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, "meter");
        AssertBlocked(InvoiceCalculation.Calculate(April, MeterPrices(0), room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration, "meter");
        AssertBlocked(InvoiceCalculation.Calculate(April, [.. MeterPrices(), .. MeterPrices()], room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration, "meter");
        AssertTotal(InvoiceCalculation.Calculate(April, [], room), 1_000_000, 1, 1_000_000);
    }

    [Fact]
    public void AServiceAlreadyIncludedInRentDoesNotRequireABillingReadingForThatObligation()
    {
        var room = Basis(rent: [new("rent", 1_000_000, Days(April, 0, 30))]);
        var included = room with { ServicesIncludedInRent = ["meter"] };

        var results = InvoiceCalculation.CalculateBatch(April, MeterPrices(), [included, room]);

        AssertTotal(results[0].Invoice, 1_000_000, 1, 1_000_000);
        AssertLine(Assert.Single(results[0].Invoice.Lines), "rent", 1_000_000, 1, 1_000_000);
        AssertBlocked(results[1].Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, "meter");
    }

    [Fact]
    public void AServiceIncludedInRentSkipsOnlyItsMissingPrice()
    {
        var room = Basis(rent: [new("rent", 1_000_000, Days(April, 0, 30))])
            with
        { ServicesIncludedInRent = ["meter"] };
        var missing = new PropertyServicePrice("meter", ServicePricing.MeterReading, null);

        AssertTotal(InvoiceCalculation.Calculate(April, [missing], room), 1_000_000, 1, 1_000_000);
        AssertBlocked(InvoiceCalculation.Calculate(April, null, room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingServicePrices);
        AssertBlocked(InvoiceCalculation.Calculate(April, [missing, missing], room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration, "meter");
        AssertBlocked(InvoiceCalculation.Calculate(April, MeterPrices(3_500.251m), room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidConfiguration, "meter");
        AssertBlocked(InvoiceCalculation.Calculate(April, MeterPrices(1_000_000_000_000m), room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.OutOfRange, "meter");
    }

    [Fact]
    public void ASecondMeterPairForTheSameServiceInOneObligationIsRejected()
    {
        var room = Basis(services:
        [
            MeterUsage(new("1"), new("2")),
            MeterUsage(new("2"), new("3")) with { LineKey = "second-read" }
        ]);

        AssertBlocked(InvoiceCalculation.Calculate(April, MeterPrices(), room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter");
    }

    [Fact]
    public void RequiresTheFirstDayAsTheBillingMonthKey()
    {
        AssertBlocked(InvoiceCalculation.Calculate(April.AddDays(1), [], Basis()),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidPeriod);
    }

    [Fact]
    public void SignedPriceConflictBlocksOnlyTheAffectedRoom()
    {
        var room = Basis("A", services: [MeterUsage(new("0"), new("1"))]);
        var result = InvoiceCalculation.CalculateBatch(April, MeterPrices(),
            [room with { HasSignedPriceConflict = true }, room with { RoomKey = "B" }]);

        AssertBlocked(result[0].Invoice, InvoiceCalculationState.PriceConflict, InvoiceIssueCode.PriceConflict);
        AssertTotal(result[1].Invoice, 3_500, 1, 3_500);
    }

    [Theory]
    [InlineData("1000000000000000")]
    [InlineData("7.0000000")]
    [InlineData("7.0000001")]
    [InlineData("0.0000000")]
    [InlineData("7.")]
    [InlineData(".7")]
    [InlineData("07")]
    [InlineData("7,5")]
    [InlineData("+7")]
    [InlineData("-1")]
    [InlineData("1e1")]
    [InlineData("７")]
    [InlineData(" 7")]
    [InlineData("7\n")]
    [InlineData("7\r\n")]
    [InlineData("7\u2028")]
    [InlineData("7\u2029")]
    [InlineData("")]
    public void RejectsInvalidOriginalMeterStringsAtEitherEndpoint(string text)
    {
        AssertBlocked(MeterInvoice(new(text), new("9")),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter");
        AssertBlocked(MeterInvoice(new("0"), new(text)),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter");
    }

    [Fact]
    public void AcceptsBothDigitBoundariesAndPreservesTheSmallestDifference()
    {
        var invoice = MeterInvoice(new("999999999999999.999998"), new("999999999999999.999999"));
        AssertTotal(invoice, 7, 2_000, 0);
        Assert.Equal(new ExactNumber(1, 1_000_000), Assert.Single(invoice.Lines).Quantity);

        AssertBlocked(MeterInvoice(new("0"), new("0." + new string('0', 200_000))),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter");
        AssertBlocked(MeterInvoice(new("2"), new("1")),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidMeterReading, "meter");
    }

    [Fact]
    public void UsesVerifiedHistoricalReadingWithoutApplyingTheNewInputDigitLimit()
    {
        var oldReading = new MeterReading("1.0000001", IsVerifiedHistorical: true);

        var invoice = MeterInvoice(oldReading, new("2"), 1);

        AssertTotal(invoice, 9_999_999, 10_000_000, 1);
        AssertLine(Assert.Single(invoice.Lines), "meter", 9_999_999, 10_000_000, 1);
    }

    internal static BillingDays Days(DateOnly from, int start, int end) => new(from.AddDays(start), from.AddDays(end));

    internal static RoomInvoiceBasis Basis(
        string room = "A", IReadOnlyList<RentSegment>? rent = null, IReadOnlyList<ServiceUsage>? services = null,
        IReadOnlyList<InvoiceAdjustment>? adjustments = null) => new(room, rent ?? [], services ?? [], adjustments ?? []);

    private static PropertyServicePrice[] MeterPrices(decimal price = 3_500) => [new("meter", ServicePricing.MeterReading, price)];

    private static ServiceUsage MeterUsage(MeterReading start, MeterReading? end) =>
        new("meter", "meter", Days(April, 0, 30), StartReading: start, EndReading: end);

    private static InvoiceCalculationResult MeterInvoice(MeterReading start, MeterReading? end, long price = 3_500) =>
        InvoiceCalculation.Calculate(April, MeterPrices(price), Basis(services: [MeterUsage(start, end)]));

    private static void AssertLine(CalculatedInvoiceLine line, string key, long numerator, long denominator, long display)
    {
        Assert.Equal(key, line.LineKey);
        Assert.Equal(new BigInteger(numerator), line.ExactAmount.Numerator);
        Assert.Equal(new BigInteger(denominator), line.ExactAmount.Denominator);
        Assert.Equal(display, line.DisplayVnd);
    }

    private static void AssertTotal(InvoiceCalculationResult invoice, BigInteger numerator, long denominator, long total)
    {
        Assert.True(invoice.CalculationAllowsIssuance);
        Assert.NotNull(invoice.ExactTotal);
        Assert.Equal(numerator, invoice.ExactTotal.Value.Numerator);
        Assert.Equal(new BigInteger(denominator), invoice.ExactTotal.Value.Denominator);
        Assert.Equal(total, invoice.TotalVnd);
        Assert.Equal(total > 0 ? InvoiceCalculationState.Ready : InvoiceCalculationState.ZeroValid, invoice.State);
        Assert.Equal(total > 0, invoice.PaymentRequired);
        Assert.Equal(total, invoice.Lines.Sum(line => line.DisplayVnd));
        Assert.Empty(invoice.Issues);
    }

    internal static void AssertBlocked(
        InvoiceCalculationResult invoice, InvoiceCalculationState state, InvoiceIssueCode code, string? key = null)
    {
        Assert.Equal(state, invoice.State);
        Assert.Equal(new InvoiceIssue(code, key), Assert.Single(invoice.Issues));
        Assert.False(invoice.CalculationAllowsIssuance);
        Assert.False(invoice.PaymentRequired);
        Assert.Null(invoice.TotalVnd);
        Assert.Null(invoice.ExactTotal);
        Assert.Empty(invoice.Lines);
    }
}
