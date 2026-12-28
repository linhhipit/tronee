using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using static Tronee.Api.Features.Billing.Domain.InvoiceItemType;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceBasisAllocationTests
{
    private static readonly DateOnly Month = new(2027, 4, 1);
    private static readonly DateTimeOffset Issued = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InvoiceRow Invoice = new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "HD2704ABCDEFGH",
        RentalContractId = Guid.NewGuid(),
        BillToUserId = Guid.NewGuid(),
        BillingMonth = Month,
        Revision = 1,
        CreatedAt = Issued,
        IssuedAt = Issued,
        DueDate = new(2027, 5, 7)
    };
    private static readonly InvoiceRevisionRow Revision = new()
    {
        InvoiceId = Invoice.Id,
        Revision = Invoice.Revision,
        IssuedAt = Issued,
        IssuedByUserId = Guid.NewGuid(),
        DueDate = Invoice.DueDate
    };

    [Fact]
    public void AcceptsPaddedWriterValuesButRetainsOriginalText()
    {
        var rows = MeterRows("1275");
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        rows[1] = rows[1] with { Details = rows[1].Details with { Quantity = "25.000" } };
        Assert.Null(Verify(issued, Invoice, Revision, rows));
        rows[0] = rows[0] with { Details = rows[0].Details with { Quantity = "1.0000" } };
        var padded = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(Verify(padded, Invoice, Revision, rows));
    }

    [Fact]
    public void DoesNotAssumeHistoricalEvidenceForOverPrecisionReadings()
    {
        var rows = MeterRows("1250.1");
        rows[1] = rows[1] with { Details = rows[1].Details with { Inputs = new("1250.0000001", "1250.1000001") } };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, rows));
    }

    [Theory]
    [InlineData("1250", "99")]
    [InlineData("1250", "abc")]
    [InlineData("1250", "-1")]
    [InlineData("1250.1", "0")]
    [InlineData("1250.1", "0.10000000000000000000000000000001")]
    public void RejectsQuantityDifferentFromMeterUsage(string end, string quantity)
    {
        var rows = MeterRows(end);
        RejectQuantity(rows, 1, quantity);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("5")]
    [InlineData("1.00000000000000000000000000000001")]
    public void RejectsWrongMonthQuantityForRentAndService(string quantity)
    {
        var rows = Calculate(10, 20);
        rows[1] = rows[1] with
        {
            ItemType = Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("1.0000", InvoiceUnits.Month, "20", new(null, null))
        };
        RejectQuantity(rows, 0, quantity);
        RejectQuantity(rows, 1, quantity);
    }

    private static void RejectQuantity(InvoiceItemRow[] rows, int index, string quantity)
    {
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        var row = rows[index];
        InvoiceItemRow[] changed = [.. rows];
        changed[index] = row with { Details = row.Details with { Quantity = quantity } };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, changed));
        Assert.Null(Verify(issued, Invoice, Revision, changed));
    }

    [Theory]
    [InlineData(30, "2.0000", 60)]
    [InlineData(30, "100.0", 3000)]
    [InlineData(1, "3.33333333330", 100)]
    [InlineData(1, "0.0333333333", 1)]
    public void RecoversPeopleBeforeCalculatingExactAmount(int days, string quantity, int amount)
    {
        var rows = Calculate(300, amount, days: days);
        rows[1] = rows[1] with
        {
            ItemType = Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new(quantity, InvoiceUnits.PersonMonth, "30", new(null, null))
        };
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        var basis = Verify(issued, Invoice, Revision, rows);
        Assert.NotNull(basis);
        Assert.Equal(new ExactNumber(amount, 1), Assert.Single(basis.Lines, line => line.ItemType == Service).ExactAmount);
        RejectQuantity(rows, 1, quantity + "00000000000000000000000000000001");
        RejectQuantity(rows, 1, "0.05");
        RejectQuantity(rows, 0, "0.0333333334");
    }

    [Theory]
    [InlineData(1, "3.3666666667", 101)]
    [InlineData(30, "101", 3030)]
    public void RejectsMoreThanOneHundredPeopleEvenWithMatchingAmount(int days, string quantity, int amount)
    {
        var rows = Calculate(300, amount, days: days);
        rows[1] = rows[1] with
        {
            ItemType = Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new(quantity, InvoiceUnits.PersonMonth, "30", new(null, null))
        };
        Assert.Equal(new ExactNumber(amount, 1), rows[1].ExactAmount());
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, rows));
    }

    [Fact]
    public void RejectsTwoDongAboveFloorCompensatedByOneBelowFloor()
    {
        var rows = Calculate(10.4m, 20.6m);
        Assert.Equal([10m, 21m], rows.Select(row => row.Amount));
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, rows));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision,
            [rows[0] with { Amount = 12 }, rows[1] with { Amount = 19 }]));
    }

    [Theory]
    [InlineData("1250", 0)]
    [InlineData("1250.1", 1)]
    public void KeepsUnchangedMeterAndSmallConsumptionDisplayingZero(string end, int tenths)
    {
        var rows = MeterRows(end);
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        var basis = Verify(issued, Invoice, Revision, rows);
        Assert.NotNull(basis);
        var service = Assert.Single(basis.Lines, line => line.ItemType == Service);
        Assert.Equal(0, service.Amount);
        Assert.Equal(new ExactNumber(tenths, 10), service.ExactAmount);
    }

    [Theory]
    [InlineData("0.00")]
    [InlineData("-1.00")]
    [InlineData("0.001")]
    [InlineData("1000000000000.00")]
    [InlineData("1,00")]
    public void RejectsInvalidMeterPriceEvenWhenExactAmountStaysZero(string price)
    {
        var rows = MeterRows("1250");
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        rows[1] = rows[1] with { Details = rows[1].Details with { UnitPrice = price } };
        Assert.Null(Verify(issued, Invoice, Revision, rows));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, rows));
    }

    [Theory]
    [InlineData(InvoiceUnits.Month, "1", "0")]
    [InlineData(InvoiceUnits.Month, "0", "0.10")]
    [InlineData(InvoiceUnits.Month, "-1", "0.10")]
    [InlineData(InvoiceUnits.Month, "0,1", "0.10")]
    [InlineData(InvoiceUnits.PersonMonth, "0", "0.10")]
    [InlineData(InvoiceUnits.PersonMonth, "-1", "-0.10")]
    public void RejectsInvalidNonMeterInputsEvenWithBalancedShares(string unit, string quantity, string price)
    {
        var rows = Calculate(10, 0.1m);
        rows[1] = rows[1] with
        {
            ItemType = Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("1", unit, "0.10", new(null, null))
        };
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        rows[1] = rows[1] with { Details = rows[1].Details with { Quantity = quantity, UnitPrice = price } };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, rows));
        Assert.Null(Verify(issued, Invoice, Revision, rows));
    }

    [Theory]
    [InlineData(InvoiceUnits.Month)]
    [InlineData(InvoiceUnits.PersonMonth)]
    public void KeepsExactServiceForOneDayDespiteShortenedQuantity(string unit)
    {
        var rows = Calculate(300, 0.1m, days: 1);
        rows[1] = rows[1] with
        {
            ItemType = Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("0.0333333333", unit, "3.00", new(null, null))
        };
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        var basis = Verify(issued, Invoice, Revision, rows);
        Assert.NotNull(basis);
        Assert.Equal(new ExactNumber(1, 10), Assert.Single(basis.Lines, line => line.ItemType == Service).ExactAmount);
    }

    [Fact]
    public void RejectsFallingMeterWithNegativePriceEvenWhenProductMatches()
    {
        var rows = MeterRows("1250.1");
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        var details = rows[1].Details;
        rows[1] = rows[1] with { Details = details with { UnitPrice = "-1.00", Inputs = new("1250.1", "1250") } };
        Assert.Equal(new ExactNumber(1, 10), rows[1].ExactAmount());
        Assert.Null(Verify(issued, Invoice, Revision, rows));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, rows));
    }

    private static InvoiceItemRow[] MeterRows(string end)
    {
        var property = Guid.NewGuid();
        var meter = Guid.NewGuid();
        var source = new InvoiceSource(property, Month,
            [new(Invoice.BillToUserId, Month, Month.AddMonths(1), 10, 1, 5)], 5,
            [new(property, meter, 1, Month, null, Issued.AddMonths(-2), ServicePricing.MeterReading)],
            new Dictionary<Guid, BilledServiceType> { [meter] = new("Power", "kWh") });
        var draft = InvoiceDraft.Create(source, [new(meter, "1250", end)], []);
        Assert.Equal(InvoiceCalculationState.Ready, draft.Calculation.State);
        var rows = draft.Lines.Select(line => InvoiceItemRow.From(line, Guid.NewGuid(), Invoice.Id, Invoice.Revision)).ToArray();
        Assert.Equal(Service, rows[1].ItemType);
        return rows;
    }

    [Fact]
    public void RejectsCompensatingChangesToWholeAmountsAtCapture()
    {
        var rows = Calculate(2_500_000, 500_000);
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision,
            [rows[0] with { Amount = 3_000_000 }, rows[1] with { Amount = 0 }]));
    }

    [Fact]
    public void RejectsAnExtraDongOnAnIntegralLineAndAnIncorrectRoundedTotal()
    {
        var rows = Calculate(10, 20.5m);
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rows[0] with { Amount = 11 }, rows[1] with { Amount = 20 }]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rows[0], rows[1] with { Amount = 20 }]));
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, rows));
    }

    [Fact]
    public void RejectsGivingTheExtraDongToTheSmallerFractionInEitherOrder()
    {
        var rows = Calculate(10.2m, 20.8m);
        var rent = rows[0] with { Amount = 11 };
        var extra = rows[1] with { Amount = 20 };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rent, extra]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [extra, rent]));
    }

    [Fact]
    public void AcceptsEitherTieAtCaptureButOnlyTheIssuedSharesAtVerification()
    {
        var rows = Calculate(10.5m, 20.5m);
        InvoiceItemRow[] other = [rows[0] with { Amount = 10 }, rows[1] with { Amount = 21 }];
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, other));
        Assert.Null(Verify(issued, Invoice, Revision, other));
    }

    [Theory]
    [InlineData(nameof(Rent), -1)]
    [InlineData(nameof(Service), -1)]
    [InlineData(nameof(Surcharge), -1)]
    [InlineData(nameof(Deduction), 1)]
    public void RejectsWrongExactSignEvenWhenTheLineDisplaysZero(string kind, int sign)
    {
        var rows = Calculate(10, sign * 0.1m);
        var type = Enum.Parse<InvoiceItemType>(kind);
        var invalid = rows[1] with
        {
            ItemType = type,
            ServiceTypeId = type == Service ? Guid.NewGuid() : null,
            Details = rows[1].Details with { Unit = type is Rent or Service ? InvoiceUnits.Month : "" }
        };
        Assert.Equal(0, invalid.Amount);
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rows[0], invalid]));
    }

    [Fact]
    public void KeepsExactPartialRentAndFractionalDeductionWhenBothDisplayZero()
    {
        var rows = Calculate(9, 10, -0.3m, days: 1);
        Assert.Equal([0m, 10m, 0m], rows.Select(row => row.Amount));
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        var basis = Verify(issued, Invoice, Revision, [.. rows.Reverse()]);
        Assert.NotNull(basis);
        Assert.Equal(new ExactNumber(3, 10), Assert.Single(basis.Lines, line => line.ItemType == Rent).ExactAmount);
        Assert.Equal(new ExactNumber(-3, 10), Assert.Single(basis.Lines, line => line.ItemType == Deduction).ExactAmount);
    }

    private static InvoiceItemRow[] Calculate(decimal rent, decimal charge, decimal? deduction = null, int days = 30)
    {
        var source = new InvoiceSource(Guid.NewGuid(), Month,
            [new(Invoice.BillToUserId, Month, Month.AddDays(days), rent, 1, 5)], null, [],
            new Dictionary<Guid, BilledServiceType>());
        var charges = new List<InvoiceCharge> { new("Adjustment", charge) };
        if (deduction.HasValue)
            charges.Add(new("Discount", deduction));
        var draft = InvoiceDraft.Create(source, [], charges);
        Assert.Equal(InvoiceCalculationState.Ready, draft.Calculation.State);
        return [.. draft.Lines.Select((line, index) => InvoiceItemRow.From(line,
            Guid.CreateVersion7(Issued.AddMilliseconds(index)), Invoice.Id, Invoice.Revision))];
    }
}
