using System.Text.Json;
using System.Globalization;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using static Tronee.Api.Features.Billing.Domain.InvoiceItemType;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceBasisTests
{
    private static readonly DateOnly Month = new(2026, 1, 1);
    private static readonly DateTimeOffset Issued = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InvoiceRow Invoice = new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "HD2601ABCDEFGH",
        RentalContractId = Guid.NewGuid(),
        BillToUserId = Guid.NewGuid(),
        BillingMonth = Month,
        Revision = 2,
        CreatedAt = Issued.AddHours(-1),
        IssuedAt = Issued,
        DueDate = new(2026, 2, 7)
    };
    private static readonly InvoiceRevisionRow Revision = new()
    {
        InvoiceId = Invoice.Id,
        Revision = Invoice.Revision,
        IssuedAt = Invoice.IssuedAt,
        IssuedByUserId = Guid.NewGuid(),
        DueDate = Invoice.DueDate
    };

    private static InvoiceItemRow Line(InvoiceItemType type, decimal price) => new()
    {
        InvoiceId = Invoice.Id,
        Revision = Invoice.Revision,
        Id = Guid.NewGuid(),
        ItemType = type,
        ServiceTypeId = type == Service ? Guid.NewGuid() : null,
        DescriptionSnapshot = type.ToString(),
        PeriodStart = Month,
        PeriodEnd = Month.AddMonths(1),
        Details = new("1", type is Rent or Service ? InvoiceUnits.Month : "",
            price.ToString("0.00", CultureInfo.InvariantCulture), new(null, null)),
        Amount = price
    };

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\u00a0")]
    public void Q12MeterUnitCannotBeBlankEvenWhenUsageMatches(string unit)
    {
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", "kWh", "10.00", new("7", "9")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        Assert.NotNull(issued);
        var changed = meter with { Details = meter.Details with { Unit = unit } };

        Assert.Equal(meter.ExactAmount(), changed.ExactAmount());
        Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rent, changed]));
    }

    [Theory]
    [InlineData("kWh")]
    [InlineData("m3")]
    [InlineData("litre")]
    [InlineData("month")]
    [InlineData("person-month")]
    public void Q12MeterUnitMustMatchTheOriginalText(string unit)
    {
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", unit, "10.00", new("7", "9")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        var basis = Verify(issued, Invoice, Revision, [rent, meter]);
        Assert.NotNull(basis);
        Assert.Equal(new ExactNumber(20, 1), Assert.Single(basis.Lines, line => line.ItemType == Service).ExactAmount);

        var changed = meter with { Details = meter.Details with { Unit = unit + " " } };
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, [rent, changed]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
    }

    [Theory]
    [InlineData("\U0001F4A1", 30, "\U0001F4A1")]
    [InlineData("e\u0301", 15, "x")]
    [InlineData(" x ", 10, " ")]
    public void Q12MeterUnitCountsUnicodeScalarsIncludingPadding(string segment, int repetitions, string extra)
    {
        var unit = string.Concat(Enumerable.Repeat(segment, repetitions));
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", unit, "10.00", new("7", "9")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        Assert.NotNull(Verify(issued, Invoice, Revision, [rent, meter]));

        var longer = meter with { Details = meter.Details with { Unit = unit + extra } };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rent, longer]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void Q12MeterUnitRejectsNullCharacterAndUnpairedSurrogates(int codeUnit)
    {
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", $"k{(char)codeUnit}Wh", "10.00", new("7", "9")) };
        Assert.Null(IssueSnapshot.Capture(Invoice, Revision, [rent, meter]));
    }

    [Theory]
    [InlineData(" kWh ", "kWh")]
    [InlineData("e\u0301", "\u00E9")]
    public void Q12MeterUnitPreservesPaddingAndComposition(string original, string alternative)
    {
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", original, "10.00", new("7", "9")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        Assert.NotNull(Verify(issued, Invoice, Revision, [rent, meter]));

        var changed = meter with { Details = meter.Details with { Unit = alternative } };
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, [rent, changed]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("price")]
    [InlineData("unit")]
    [InlineData("startReading")]
    [InlineData("endReading")]
    [InlineData("readings")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("description")]
    [InlineData("service")]
    public void Q12LineProofChecksStoredFieldsEvenWhenTheMeterStandsStill(string field)
    {
        var rent = Line(Rent, 100);
        var details = new InvoiceItemDetails("0", "kWh", "3500.00", new("1250", "1250"));
        var meter = Line(Service, 0) with { Details = details };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        Assert.NotNull(issued);
        var changed = field switch
        {
            "quantity" => meter with { Details = details with { Quantity = "0.000" } },
            "price" => meter with { Details = details with { UnitPrice = "1.00" } },
            "unit" => meter with { Details = details with { Unit = "m3" } },
            "startReading" => meter with { Details = details with { Inputs = new("1250.0", "1250") } },
            "endReading" => meter with { Details = details with { Inputs = new("1250", "1250.0") } },
            "readings" => meter with { Details = details with { Inputs = new("1251", "1251") } },
            "start" => meter with { PeriodStart = Month.AddDays(1) },
            "end" => meter with { PeriodEnd = Month.AddDays(30) },
            "description" => meter with { DescriptionSnapshot = "Electricity" },
            "service" => meter with { ServiceTypeId = Guid.NewGuid() },
            _ => throw new ArgumentException(field)
        };

        Assert.Equal(meter.ExactAmount(), changed.ExactAmount());
        Assert.NotNull(IssueSnapshot.Capture(Invoice, Revision, [rent, changed]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, changed]));
    }

    [Fact]
    public void Q12LineProofAcceptsReloadedRowsAndReorderedJsonKeys()
    {
        var rent = Line(Rent, 100);
        var meter = Line(Service, 20) with { Details = new("2", "kWh", "10.00", new("7", "9")) };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, meter]);
        var details = JsonSerializer.Deserialize<InvoiceItemDetails>(
            """{"Inputs":{"EndReading":"9","StartReading":"7"},"UnitPrice":"10.00","Unit":"kWh","Quantity":"2"}""");
        var copy = JsonSerializer.Deserialize<InvoiceItemRow>(JsonSerializer.Serialize(rent));
        Assert.NotNull(details);
        Assert.NotNull(copy);
        Assert.NotNull(Verify(issued, Invoice, Revision, [meter with { Details = details }, copy]));
    }

    [Fact]
    public void Pay15_RequiresTheIssuedSetEvenWhenAddedLinesCancelOut()
    {
        InvoiceItemRow[] items = [Line(Rent, 2_500_000), Line(Service, 500_000)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        Assert.NotNull(Verify(issued, Invoice, Revision, items));
        Assert.Null(Verify(null, Invoice, Revision, items));
        Assert.Null(Verify(issued, Invoice, Revision, [.. items, Line(Rent, 2_500_000), Line(Deduction, -2_500_000)]));
    }

    [Theory]
    [InlineData(4_000_000, -200_000, 4_300_000)]
    [InlineData(2_500_000, 0, 3_000_000)]
    public void Pay14And15_PreserveRentIndependentlyOfTheDisplayedTotal(int rent, int adjustment, int total)
    {
        InvoiceItemRow[] items = [Line(Rent, rent), Line(Service, 500_000)];
        if (adjustment != 0)
            items = [.. items, Line(Deduction, adjustment)];

        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var current = Invoice with { Status = InvoiceStatus.Paid, PaidAt = Issued.AddDays(1) };
        var basis = Verify(issued, current, Revision, [.. items.Reverse()]);
        Assert.NotNull(basis);
        Assert.Equal(total, basis.Lines.Sum(line => line.Amount));
        var rental = Assert.Single(basis.Lines, line => line.ItemType == Rent);
        Assert.Equal(items[0].Id, rental.Id);
        Assert.Equal(new ExactNumber(rent, 1), rental.ExactAmount);
        Assert.Equal(Revision.IssuedByUserId, basis.Invoice.IssuedByUserId);
        Assert.Equal(Invoice.BillToUserId, basis.Invoice.BillToUserId);
    }

    [Fact]
    public void FractionalRentUsesDaysAndPriceAndDetectsAChangeWithinOneDisplayedDong()
    {
        var draft = new InvoiceDraftLine(Rent, null, "Rent", Month, Month.AddDays(1), InvoiceUnits.Month, null,
            new("rent", InvoiceLineKind.Rent, 309, new(1, 31), new(309, 31), 10));
        var rent = InvoiceItemRow.From(draft, Guid.NewGuid(), Invoice.Id, Invoice.Revision);
        Assert.Equal("0.0322580645", rent.Details.Quantity);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent]);
        var basis = Verify(issued, Invoice, Revision, [rent]);
        Assert.NotNull(basis);
        var line = Assert.Single(basis.Lines);
        Assert.Equal(new ExactNumber(309, 31), line.ExactAmount);
        Assert.Equal(10, line.Amount);
        var changed = rent with { Details = rent.Details with { UnitPrice = "310.00" } };
        Assert.Null(Verify(issued, Invoice, Revision, [changed]));
    }

    [Fact]
    public void SnapshotAndBasisDoNotAliasEitherArray()
    {
        var rent = Line(Rent, 100);
        InvoiceItemRow[] source = [rent];
        InvoiceItemRow[] read = [rent];
        var issued = IssueSnapshot.Capture(Invoice, Revision, source);
        source[0] = Line(Service, 100);
        Assert.Null(Verify(issued, Invoice, Revision, source));
        var basis = Verify(issued, Invoice, Revision, read);
        Assert.NotNull(basis);
        read[0] = source[0];
        Assert.Equal(rent.Id, Assert.Single(basis.Lines).Id);
        Assert.NotNull(Verify(issued, Invoice, Revision, [rent]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditingOrPaidInvoicesCanVerifyOnlyTheirIssuedRevisionButCannotCapture(bool paid)
    {
        var rent = Line(Rent, 100);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent]);
        var current = paid
            ? Invoice with { Status = InvoiceStatus.Paid, PaidAt = Issued.AddDays(1) }
            : Invoice with { EditingStartedAt = Issued.AddHours(1) };

        Assert.NotNull(Verify(issued, current, Revision, [rent]));
        Assert.Null(IssueSnapshot.Capture(current, Revision, [rent]));
        var next = Invoice.Revision + 1;
        Assert.Null(Verify(issued, current with { Revision = next }, Revision with { Revision = next },
            [rent with { Revision = next }]));
    }

    [Fact]
    public void ComparesEachKeyKindAndDisplayedShareEvenWhenTotalsMatch()
    {
        // Both service IDs sort between rent and surcharge under Guid.CompareTo.
        var rent = Line(Rent, 100) with { Id = new Guid("00000000-0000-0000-0000-000000000001") };
        var service = Line(Service, 20) with { Id = new Guid("00000000-0000-0000-0000-000000000002") };
        var replacement = service with { Id = new Guid("00000000-0000-0000-0000-000000000003") };
        var extra = Line(Surcharge, 10) with { Id = new Guid("00000000-0000-0000-0000-000000000004") };
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, service, extra]);
        Assert.NotNull(Verify(issued, Invoice, Revision, [extra, rent, service]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, service]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, replacement, extra]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, service, extra, Line(Service, 0)]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent, service with { ItemType = Rent, ServiceTypeId = null }, extra]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent with { Id = service.Id }, service with { Id = rent.Id }, extra]));
        Assert.Null(Verify(issued, Invoice, Revision, [rent with { Amount = 101 }, service with { Amount = 19 }, extra]));
    }

    [Fact]
    public void RejectsMissingOrCorruptDataAtBothBoundaries()
    {
        var rent = Line(Rent, 100);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent]);
        InvoiceItemRow[]?[] invalid =
        [
            null, [], [null!], [rent, rent], [rent with { Id = Guid.Empty }],
            [rent with { InvoiceId = Guid.NewGuid() }], [rent, Line(Service, 20) with { Revision = 1 }],
            [rent with { ItemType = (InvoiceItemType)99 }], [rent with { Amount = 101 }],
            [rent with { Details = null! }], [rent with { Details = rent.Details with { UnitPrice = "bad" } }],
            [rent with { Details = rent.Details with { Inputs = new("1", null) } }]
        ];
        foreach (var items in invalid)
        {
            Assert.Null(IssueSnapshot.Capture(Invoice, Revision, items));
            Assert.Null(Verify(issued, Invoice, Revision, items));
        }

        Assert.Null(IssueSnapshot.Capture(null, Revision, [rent]));
        Assert.Null(IssueSnapshot.Capture(Invoice, null, [rent]));
        Assert.Null(Verify(issued, null, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice, null, [rent]));
        Assert.Null(IssueSnapshot.Capture(Invoice with { DueDate = null }, Revision with { DueDate = null }, [rent]));
        Assert.Null(Verify(issued, Invoice with { Status = InvoiceStatus.Paid }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { Status = InvoiceStatus.Cancelled }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { Status = InvoiceStatus.NoPaymentRequired }, Revision, [rent]));
    }

    [Fact]
    public void RejectsInternallyInconsistentRevisionsAndCoherentSubstitutions()
    {
        var rent = Line(Rent, 100);
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent]);
        var id = Guid.NewGuid();
        var time = Issued.AddTicks(1);
        var due = Invoice.DueDate!.Value.AddDays(1);
        InvoiceRevisionRow[] mismatches =
        [
            Revision with { InvoiceId = id }, Revision with { Revision = 3 },
            Revision with { IssuedAt = time }, Revision with { DueDate = due }
        ];
        foreach (var other in mismatches)
        {
            Assert.Null(IssueSnapshot.Capture(Invoice, other, [rent]));
            Assert.Null(Verify(issued, Invoice, other, [rent]));
        }

        Assert.Null(Verify(issued, Invoice with { Id = id }, Revision with { InvoiceId = id }, [rent with { InvoiceId = id }]));
        Assert.Null(Verify(issued, Invoice with { Revision = 3 }, Revision with { Revision = 3 }, [rent with { Revision = 3 }]));
        Assert.Null(Verify(issued, Invoice with { IssuedAt = time }, Revision with { IssuedAt = time }, [rent]));
        Assert.Null(Verify(issued, Invoice with { DueDate = due }, Revision with { DueDate = due }, [rent]));
        Assert.Null(Verify(issued, Invoice, Revision with { IssuedByUserId = id }, [rent]));
        Assert.Null(Verify(issued, Invoice with { InvoiceNumber = "HD2601ABCDEFGJ" }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { RentalContractId = id }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { BillToUserId = id }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { BillingMonth = Month.AddMonths(1) }, Revision, [rent]));
        Assert.Null(Verify(issued, Invoice with { CreatedAt = Issued }, Revision, [rent]));
    }
}
