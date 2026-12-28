using System.Numerics;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using static Tronee.Api.Features.Billing.Domain.InvoiceItemType;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceBasisPriceTests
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

    private static InvoiceItemRow Row(InvoiceItemType type, string price, long share) => new()
    {
        InvoiceId = Invoice.Id,
        Revision = Invoice.Revision,
        Id = Guid.NewGuid(),
        ItemType = type,
        ServiceTypeId = type == Service ? Guid.NewGuid() : null,
        DescriptionSnapshot = type.ToString(),
        PeriodStart = Month,
        PeriodEnd = Month.AddMonths(1),
        Details = new("1", type is Rent or Service ? InvoiceUnits.Month : "", price, new(null, null)),
        Amount = share
    };

    private static InvoiceItemRow OneDayRent(string price, long share) => Row(Rent, price, share) with
    {
        PeriodEnd = Month.AddDays(1),
        Details = new("0.0333333333", InvoiceUnits.Month, price, new(null, null))
    };

    private static InvoiceBasis Accept(params InvoiceItemRow[] rows)
    {
        var issued = IssueSnapshot.Capture(Invoice, Revision, rows);
        Assert.NotNull(issued);
        var basis = Verify(issued, Invoice, Revision, rows);
        Assert.NotNull(basis);
        return basis;
    }

    [Theory]
    [InlineData("9.999", InvoiceUnits.Month, null, null)]
    [InlineData("10", InvoiceUnits.PersonMonth, null, null)]
    [InlineData("10", InvoiceUnits.Month, "0", "0.999")]
    [InlineData("10", InvoiceUnits.Month, "0", "1")]
    [InlineData("-10", InvoiceUnits.Month, "1", "0")]
    public void RejectsInvalidRentDespiteSameDisplayedTotal(string price, string unit, string? start, string? end)
    {
        var rent = Row(Rent, "10", 10);
        var service = Row(Service, "30", 30);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, service]);
        Assert.NotNull(issued);
        var changed = rent with { Details = new("1", unit, price, new(start, end)) };
        Assert.Equal(new BigInteger(40), (changed.ExactAmount() + service.ExactAmount()).RoundToWholeVnd());
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [changed, service]));
        Assert.Null(Verify(issued, Invoice, Revision, [changed, service]));
    }

    [Theory]
    [InlineData("Rent", "10", "10.00000000000000000000000000000001", 10)]
    [InlineData("Service", "20.60", "20.60000000000000000000000000000001", 21)]
    [InlineData("Surcharge", "10", "10.00000000000000000000000000000001", 10)]
    [InlineData("Deduction", "-10", "-10.00000000000000000000000000000001", -10)]
    public void RejectsPrecisionLostByDecimalParsing(string kind, string price, string corrupt, int share)
    {
        var row = Row(Enum.Parse<InvoiceItemType>(kind), price, share);
        var other = Row(Service, "30", 30);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [row, other]);
        Assert.NotNull(issued);
        var changed = row with { Details = row.Details with { UnitPrice = corrupt } };
        Assert.Equal(row.ExactAmount(), changed.ExactAmount());
        Assert.Null(Verify(issued, Invoice, Revision, [changed, other]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [changed, other]));
    }

    [Fact]
    public void RejectsPricesOutsideMoneyRangeEvenWithValidShares()
    {
        var other = Row(Service, "30", 30);
        var day = OneDayRent("999999999999.99", 33_333_333_333);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [day, other]);
        Assert.NotNull(issued);
        var changed = day with { Details = day.Details with { UnitPrice = "1000000000000" } };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [changed, other]));
        Assert.Null(Verify(issued, Invoice, Revision, [changed, other]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [Row(Surcharge, "10.001", 10), other]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [Row(Deduction, "-10.001", -10), other]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [Row(Surcharge, "-10", -10), other]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [Row(Deduction, "10", 10), other]));
    }

    [Theory]
    [InlineData("9.99")]
    [InlineData("+0009.99000000000000000000000000000000")]
    public void KeepsExactRentBeforeRounding(string price)
    {
        var rent = Row(Rent, "10", 10);
        var service = Row(Service, "30.", 30);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, service]);
        Assert.NotNull(issued);
        var changed = rent with { Details = rent.Details with { UnitPrice = price } };
        Assert.Null(Verify(issued, Invoice, Revision, [changed, service]));
        var basis = Accept(changed, service);
        Assert.Equal(new ExactNumber(999, 100), Assert.Single(basis.Lines, line => line.ItemType == Rent).ExactAmount);
    }

    [Fact]
    public void KeepsOneDayZeroShareStationaryMeterAndSignedAdjustments()
    {
        var day = OneDayRent(".01", 0);
        var meter = Row(Service, "999999999999.99", 0) with { Details = new("0", "kWh", "999999999999.99", new("1", "1")) };
        var basis = Accept(day, meter, Row(Surcharge, "+10.99", 11),
            Row(Deduction, "-10.9900", -11), Row(Service, "30", 30));
        Assert.Equal(new ExactNumber(1, 3000), Assert.Single(basis.Lines, line => line.ItemType == Rent).ExactAmount);
    }

    [Theory]
    [InlineData("abc", "", null, null)]
    [InlineData("2", "", null, null)]
    [InlineData("1.00000000000000000000000000000001", "", null, null)]
    [InlineData("0.99999999999999999999999999999999", "", null, null)]
    [InlineData("1", " ", null, null)]
    [InlineData("1", "", "0", "1")]
    public void RejectsInvalidAdjustmentShape(string quantity, string unit, string? start, string? end)
    {
        var rent = Row(Rent, "30", 30);
        foreach (var row in new[] { Row(Surcharge, "10.25", 10), Row(Deduction, "-10.25", -10) })
        {
            var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, row]);
            Assert.NotNull(issued);
            var changed = row with { Details = new(quantity, unit, row.Details.UnitPrice, new(start, end)) };
            Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
            Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rent, changed]));
        }
    }

    [Theory]
    [InlineData("1.0000")]
    [InlineData("+0001.00000000000000000000000000000000")]
    public void AcceptsEquivalentAdjustmentQuantityButKeepsOriginalEvidence(string quantity)
    {
        var rent = Row(Rent, "30", 30);
        var row = Row(Deduction, "-.25", 0);
        var changed = row with { Details = row.Details with { Quantity = quantity } };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, row]);
        Assert.NotNull(issued);
        Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
        Accept(rent, changed);
    }

    [Theory]
    [InlineData("Surcharge", true)]
    [InlineData("Surcharge", false)]
    [InlineData("Deduction", true)]
    [InlineData("Deduction", false)]
    [InlineData("Service", true)]
    [InlineData("Service", false)]
    [InlineData("Rent", true)]
    [InlineData("Rent", false)]
    public void RejectsLineOutsideLeapFebruaryWithUnchangedAmounts(string kind, bool before)
    {
        var invoice = Invoice with { BillingMonth = new(2024, 2, 1) };
        var rows = new[]
        {
            Row(Rent, "2900", 2900),
            Row(Service, "1", 29) with { Details = new("29", "kWh", "1", new("0", "29")) },
            Row(Surcharge, "10.45", 11),
            Row(Deduction, "-2.60", -3)
        }.Select(row => row with { PeriodStart = invoice.BillingMonth, PeriodEnd = new(2024, 3, 1) }).ToArray();
        var issued = IssueSnapshot.Capture(invoice, Revision, rows);
        Assert.NotNull(Verify(issued, invoice, Revision, rows));

        var index = Array.FindIndex(rows, row => row.ItemType.ToString() == kind);
        var line = rows[index];
        // Move rent by a whole leap cycle so the monthly quantity remains exactly one.
        rows[index] = line.ItemType == Rent
            ? line with { PeriodStart = line.PeriodStart.AddYears(before ? -4 : 4), PeriodEnd = line.PeriodEnd.AddYears(before ? -4 : 4) }
            : before ? line with { PeriodStart = new(2024, 1, 31) } : line with { PeriodEnd = new(2024, 3, 2) };
        Assert.Equal(line.ExactAmount(), rows[index].ExactAmount());
        Assert.Null(Verify(issued, invoice, Revision, rows));
        Assert.Null(IssueSnapshot.Capture(invoice, Revision, rows));
    }

    [Theory]
    [InlineData(-1, 30)]
    [InlineData(0, 31)]
    public void RejectsServiceBeyondBillingMonthEvenWithUnchangedUsage(int start, int end)
    {
        var row = Row(Service, "10", 10) with { Details = new("1", "kWh", "10", new("0", "1")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [row]);
        Assert.NotNull(issued);
        var changed = row with { PeriodStart = Month.AddDays(start), PeriodEnd = Month.AddDays(end) };
        Assert.Null(Verify(issued, Invoice, Revision, [changed]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [changed]));
    }

    [Theory]
    [InlineData(InvoiceUnits.Month)]
    [InlineData(InvoiceUnits.PersonMonth)]
    public void RejectsFullServiceMonthFromAnotherPeriod(string unit)
    {
        var row = Row(Service, "10", 10) with { Details = new("1", unit, "10", new(null, null)) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [row]);
        Assert.NotNull(issued);
        var changed = row with { PeriodStart = Month.AddMonths(1), PeriodEnd = Month.AddMonths(2) };
        Assert.Null(Verify(issued, Invoice, Revision, [changed]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [changed]));
    }

    [Fact]
    public void AcceptsPartialServiceInLastRepresentableMonth()
    {
        var invoice = Invoice with { BillingMonth = new(9999, 12, 1) };
        var row = Row(Service, "31", 30) with
        {
            PeriodStart = invoice.BillingMonth,
            PeriodEnd = DateOnly.MaxValue,
            Details = new("0.9677419355", InvoiceUnits.Month, "31", new(null, null))
        };
        var issued = IssueSnapshot.Capture(invoice, Revision, [row]);
        Assert.NotNull(Verify(issued, invoice, Revision, [row]));
    }
}
