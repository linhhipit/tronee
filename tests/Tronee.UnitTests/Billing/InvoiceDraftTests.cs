using System.Globalization;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceDraftTests
{
    private static readonly Guid Property = Guid.NewGuid();
    private static readonly Guid Payer = Guid.NewGuid();
    private static readonly Guid Power = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Internet = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Waste = new("00000000-0000-0000-0000-000000000003");
    private static readonly DateOnly April = new(2027, 4, 1);

    [Fact]
    public void Inv01_Inv11_BillsRentAndServicesForTheDaysOfTheContractInTheMonth()
    {
        var draft = InvoiceDraft.Create(Source(April, [Slice(April, new(2027, 4, 15))],
            Price(Internet, ServicePricing.PerMonth, 100_000)), [], []);

        Assert.Collection(draft.Lines,
            line => AssertLine(line, InvoiceItemType.Rent, "Giá thuê", "month", 1_400_000),
            line => AssertLine(line, InvoiceItemType.Service, "Internet", "month", 46_667));
        Assert.All(draft.Lines, line => Assert.Equal((April, new DateOnly(2027, 4, 15)), (line.PeriodStart, line.PeriodEnd)));
        Assert.Equal(1_446_667, draft.Calculation.TotalVnd);
    }

    [Fact]
    public void Bill01_AChangeOfRentOrOccupantsStartsNewLinesAndNeverMergesQuantities()
    {
        var change = new DateOnly(2027, 4, 11);
        var draft = InvoiceDraft.Create(Source(April,
            [Slice(April, change, rent: 3_000_000, occupants: 1), Slice(change, new(2027, 5, 1), rent: 3_600_000, occupants: 2)],
            Price(Waste, ServicePricing.PerPersonPerMonth, 30_000), Price(Power, ServicePricing.MeterReading, 4_000)),
            [new(Power, "120", "145")], []);

        Assert.Equal([
            (InvoiceItemType.Rent, April, change, 1_000_000L), (InvoiceItemType.Rent, change, new(2027, 5, 1), 2_400_000L),
            // One pair of readings covers the month, so the meter keeps one line.
            (InvoiceItemType.Service, April, new(2027, 5, 1), 100_000L),
            (InvoiceItemType.Service, April, change, 10_000L), (InvoiceItemType.Service, change, new(2027, 5, 1), 40_000L)],
            draft.Lines.Select(line => (line.Type, line.PeriodStart, line.PeriodEnd, line.Calculated.DisplayVnd)));
        Assert.Equal(["0.3333333333", "0.6666666667", "25", "0.3333333333", "1.3333333333"], Rows(draft).Select(row => row.Details.Quantity));
    }

    [Fact]
    public void Inv02_EachAdjustmentIsItsOwnLineInTheOrderEntered()
    {
        var draft = InvoiceDraft.Create(Source(April, [Slice(April, new(2027, 5, 1))]), [],
            [new("Sửa khóa", 150_000), new("Giảm do giao trễ", -100_000)]);

        Assert.Equal([(InvoiceItemType.Rent, "Giá thuê", 3_000_000L), (InvoiceItemType.Surcharge, "Sửa khóa", 150_000L),
            (InvoiceItemType.Deduction, "Giảm do giao trễ", -100_000L)],
            draft.Lines.Select(line => (line.Type, line.Description, line.Calculated.DisplayVnd)));
        Assert.Equal(3_050_000, draft.Calculation.TotalVnd);
        Assert.Equal(["150000.00", "-100000.00"], Rows(draft).Skip(1).Select(row => row.Details.UnitPrice));
    }

    [Theory]
    [InlineData(null, "145", InvoiceIssueCode.MissingRequiredData)]
    [InlineData("120", null, InvoiceIssueCode.MissingRequiredData)]
    [InlineData("120", "119", InvoiceIssueCode.InvalidMeterReading)]
    [InlineData("120", "1e3", InvoiceIssueCode.InvalidMeterReading)]
    public void Inv13_AMissingOrWrongReadingBlocksTheInvoice(string? start, string? end, object code)
    {
        var draft = InvoiceDraft.Create(Metered(), [new(Power, start, end)], []);
        AssertBlocked(draft, (InvoiceIssueCode)code, $"2:{Power:D}");
    }

    [Fact]
    public void Inv13_AReadingThatNoPriceUsesOrThatRepeatsIsReported()
    {
        AssertBlocked(InvoiceDraft.Create(Metered(), [new(Power, "1", "2"), new(Internet, "1", "2")], []),
            InvoiceIssueCode.InvalidMeterReading, $"2:{Internet:D}");
        var repeated = InvoiceDraft.Create(Metered(), [new(Power, "1", "2"), new(Power, "1", "3")], []);
        Assert.False(repeated.Calculation.CalculationAllowsIssuance);
        Assert.Contains(new(InvoiceIssueCode.InvalidMeterReading, $"2:{Power:D}"), repeated.Calculation.Issues);
    }

    [Fact]
    public void Inv10_Inv13_ZeroTotalNeedsNoPaymentAndANegativeTotalIsBlocked()
    {
        var source = Source(April, [Slice(April, new(2027, 5, 1))]);
        var zero = InvoiceDraft.Create(source, [], [new("Miễn tiền thuê", -3_000_000)]);
        Assert.Equal((true, false, 0L), (zero.Calculation.CalculationAllowsIssuance, zero.Calculation.PaymentRequired, zero.Calculation.TotalVnd));
        AssertBlocked(InvoiceDraft.Create(source, [], [new("Giảm quá mức", -3_000_001)]), InvoiceIssueCode.NegativeTotal, null);
    }

    [Theory]
    [InlineData("2027-05-04", 5, "2027-05-05")]
    [InlineData("2027-05-05", 5, "2027-06-05")]
    [InlineData("2027-05-10", 5, "2027-06-05")]
    [InlineData("2027-12-05", 5, "2028-01-05")]
    [InlineData("2027-05-01", 2, "2027-05-02")]
    // Older contracts can still have day 1 (D57-188).
    [InlineData("2027-05-01", 1, "2027-06-01")]
    [InlineData("2027-01-31", 28, "2027-02-28")]
    public void Inv08_TheDueDateIsTheFirstPaymentDayAfterTheDayOfIssue(string issued, int paymentDay, string due) =>
        Assert.Equal(DateOnly.Parse(due, CultureInfo.InvariantCulture),
            InvoiceDates.DueDate(DateOnly.Parse(issued, CultureInfo.InvariantCulture), paymentDay));

    [Theory]
    [InlineData(2027, 2, 13, 1)]
    [InlineData(2028, 2, 14, 2)]
    [InlineData(2027, 4, 14, 3)]
    [InlineData(2027, 5, 17, 7)]
    [InlineData(2027, 5, 31, 100)]
    public void D57125_TheStoredLineGivesBackTheExactAmount(int year, int month, int days, int occupants)
    {
        var start = new DateOnly(year, month, 1);
        var draft = InvoiceDraft.Create(Source(start, [Slice(start, start.AddDays(days), rent: 3_333_333.33m, occupants: occupants)],
            Price(Power, ServicePricing.MeterReading, 3_457.89m), Price(Internet, ServicePricing.PerMonth, 99_999.99m),
            Price(Waste, ServicePricing.PerPersonPerMonth, 33_333.33m)),
            [new(Power, "120.000001", "145.123456")], [new("Phụ thu", 0.55m), new("Khấu trừ", -0.15m)]);

        AssertRebuilt(draft);
        var rent = Rows(draft)[0];
        Assert.Equal(new ExactNumber(333_333_333L * days, 100L * DateTime.DaysInMonth(year, month)), rent.ExactAmount());
    }

    [Fact]
    public void D57125_AnAllocatedDongDoesNotChangeTheExactAmount()
    {
        // Two halves of 1 dong: each rounds up alone, the total is 1.
        var middle = new DateOnly(2027, 4, 16);
        var draft = InvoiceDraft.Create(Source(April, [Slice(April, middle, rent: 1), Slice(middle, new(2027, 5, 1), rent: 1)]), [], []);
        Assert.Equal([1L, 0L], draft.Lines.Select(line => line.Calculated.DisplayVnd));
        AssertRebuilt(draft);
        Assert.All(Rows(draft), row => Assert.Equal(new ExactNumber(1, 2), row.ExactAmount()));
    }

    [Fact]
    public void AChangedQuantityOfPeopleIsNotAccepted()
    {
        var draft = InvoiceDraft.Create(Source(April, [Slice(April, new(2027, 4, 15), occupants: 2)],
            Price(Waste, ServicePricing.PerPersonPerMonth, 30_000)), [], []);
        var row = Rows(draft)[1];
        Assert.Equal("0.9333333333", row.Details.Quantity);
        Assert.Equal(new ExactNumber(28_000, 1), row.ExactAmount());
        Assert.Throws<InvalidOperationException>(() => (row with { Details = row.Details with { Quantity = "0.95" } }).ExactAmount());
    }

    [Theory]
    [InlineData(14, 30, "0.4666666667")]
    [InlineData(1, 1, "1")]
    [InlineData(-1, 4, "-0.25")]
    [InlineData(0, 1, "0")]
    [InlineData(100, 1, "100")]
    public void QuantitiesAreWrittenAsPlainDecimals(long numerator, long denominator, string text) =>
        Assert.Equal(text, new ExactNumber(numerator, denominator).ToDecimalText(10));

    private static void AssertRebuilt(InvoiceDraft draft)
    {
        Assert.True(draft.Calculation.CalculationAllowsIssuance);
        var rows = Rows(draft);
        Assert.Equal(draft.Lines.Select(line => line.Calculated.ExactAmount), rows.Select(row => row.ExactAmount()));
        var total = rows.Aggregate(default(ExactNumber), (sum, row) => sum + row.ExactAmount());
        Assert.Equal(draft.Calculation.ExactTotal, total);
        Assert.Equal(rows.Sum(row => row.Amount), (decimal)total.RoundToWholeVnd());
    }

    private static void AssertLine(InvoiceDraftLine line, InvoiceItemType type, string description, string unit, long amount) =>
        Assert.Equal((type, description, unit, amount), (line.Type, line.Description, line.Unit, line.Calculated.DisplayVnd));

    private static void AssertBlocked(InvoiceDraft draft, InvoiceIssueCode code, string? line)
    {
        Assert.False(draft.Calculation.CalculationAllowsIssuance);
        Assert.Empty(draft.Lines);
        Assert.Equal(new(code, line), Assert.Single(draft.Calculation.Issues));
    }

    private static InvoiceItemRow[] Rows(InvoiceDraft draft) =>
        [.. draft.Lines.Select(line => InvoiceItemRow.From(line, Guid.NewGuid(), Guid.NewGuid(), 1))];

    private static InvoiceSource Metered() =>
        Source(April, [Slice(April, new(2027, 5, 1))], Price(Power, ServicePricing.MeterReading, 4_000));

    private static BillingTermSlice Slice(DateOnly start, DateOnly end, decimal rent = 3_000_000, int occupants = 1) =>
        new(Payer, start, end, rent, occupants, 5);

    private static ServicePriceVersion Price(Guid service, ServicePricing method, decimal price) =>
        new(Property, service, price, new(2027, 1, 1), null, new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), method);

    private static InvoiceSource Source(DateOnly month, BillingTermSlice[] terms, params ServicePriceVersion[] prices) =>
        new(Property, month, terms, null, prices, new Dictionary<Guid, BilledServiceType>
        {
            [Power] = new("Điện", "kWh"),
            [Internet] = new("Internet", null),
            [Waste] = new("Phí rác", null)
        });
}
