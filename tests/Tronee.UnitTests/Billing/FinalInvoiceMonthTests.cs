using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed class FinalInvoiceMonthTests
{
    private static readonly DateOnly June = new(2027, 6, 1);
    private static readonly DateOnly Change = June.AddDays(15);
    private static readonly DateOnly July = June.AddMonths(1);
    private static readonly Guid PayerB = Guid.NewGuid();
    private static readonly BillingTermSlice[] Terms =
    [
        new(PayerB, June, Change, 3_000_000, 2, 5),
        new(PayerB, Change, July, 3_600_000, 2, 5)
    ];

    private readonly InvoiceRow invoice = new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "HD2706ABCDEFGH",
        RentalContractId = Guid.NewGuid(),
        BillToUserId = PayerB,
        BillingMonth = June,
        Status = InvoiceStatus.Paid,
        DueDate = new DateOnly(2027, 7, 5),
        Revision = 2,
        IssuedAt = new DateTimeOffset(2027, 7, 1, 0, 0, 0, TimeSpan.Zero),
        PaidAt = new DateTimeOffset(2027, 7, 2, 0, 0, 0, TimeSpan.Zero)
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnePaidInvoiceProvesBothProjectedJuneTermsInEitherLineOrder(bool reverse)
    {
        var (first, second) = RentLines(invoice);
        var result = Project([invoice], reverse ? [second, first] : [first, second]);

        Assert.Equal(invoice.Id, Assert.Single(result.Evidence).InvoiceId);
        var reference = $"invoice/{invoice.Id:D}/revision/2";
        Assert.Equal(Terms.Select(term => new FinalInvoiceEvidence(term, BillingState.Paid, reference)),
            result.Facts.FinalInvoices);
    }

    [Fact]
    public void CurrentRevisionMustProveBothTermsWithoutBorrowingAnOlderLine()
    {
        var (first, second) = RentLines(invoice);
        var previous = first with { Revision = invoice.Revision - 1 };
        AssertMissing([invoice], [previous, second]);
        var result = Project([invoice], [previous, second, first]);
        Assert.All(result.Facts.FinalInvoices, fact => Assert.Equal(BillingState.Paid, fact.State));
        Assert.Equal(2, result.Facts.FinalInvoices.Count);
    }

    [Fact]
    public void MovingOneDongAcrossRentsInvalidatesBothTermsEvenWhenTheTotalMatches()
    {
        var (first, second) = RentLines(invoice);
        AssertMissing([invoice], [first with { Amount = first.Amount - 1 }, second with { Amount = second.Amount + 1 }]);
    }

    [Fact]
    public void BothTermsRequireExactlyOneRentLineForEachPriceAndPeriod()
    {
        var (first, second) = RentLines(invoice);
        AssertMissing([invoice], [first]);
        AssertMissing([invoice], [second]);
        AssertMissing([invoice], [first, second, first]);

        // Keep the amounts valid even for the wrong prices and the wrong change date.
        AssertMissing([invoice], [first with { Details = second.Details, Amount = second.Amount },
            second with { Details = first.Details, Amount = first.Amount }]);
        var early = June.AddDays(12);
        AssertMissing([invoice],
        [
            first with { End = early, Details = first.Details with { Quantity = "0.4" }, Amount = 1_200_000 },
            second with { Start = early, Details = second.Details with { Quantity = "0.6" }, Amount = 2_160_000 }
        ]);
    }

    [Fact]
    public void WrongPayerOrExtraEffectiveInvoiceLeavesBothTermsMissing()
    {
        var other = invoice with { Id = Guid.NewGuid(), InvoiceNumber = "HD2706BCDEFGHJ", BillToUserId = Guid.NewGuid() };
        var (first, second) = RentLines(invoice);
        var (left, right) = RentLines(other);

        AssertMissing([other], [left, right]);
        AssertMissing([invoice, other], [first, second, left, right]);
        AssertMissing([invoice, other with { BillToUserId = PayerB }], [first, second, left, right]);
    }

    [Fact]
    public void EachMonthlyServiceRequiresOneLinePerTermAtTheSamePriceInTheCurrentRevision()
    {
        var (first, second) = RentLines(invoice);
        var internetFirst = first with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = first.Details with { UnitPrice = "100000.00" },
            Amount = 50_000
        };
        var internetSecond = internetFirst with { Start = Change, End = July };
        var wasteFirst = internetFirst with
        {
            ServiceTypeId = Guid.NewGuid(),
            Details = internetFirst.Details with { UnitPrice = "40000.00" },
            Amount = 20_000
        };
        var wasteSecond = wasteFirst with { Start = Change, End = July };

        var result = Project([invoice], [wasteSecond, internetSecond, second, wasteFirst, internetFirst, first]);
        var reference = $"invoice/{invoice.Id:D}/revision/{invoice.Revision}";
        Assert.Equal(Terms.Select(term => new FinalInvoiceEvidence(term, BillingState.Paid, reference)),
            result.Facts.FinalInvoices);

        AssertMissing([invoice], [first, second, internetFirst with { ServiceTypeId = null },
            internetSecond with { ServiceTypeId = null }]);
        AssertMissing([invoice], [first, second, internetFirst, internetSecond with
        {
            Details = new("1", InvoiceUnits.PersonMonth, "100000.00", new(null, null)),
            Amount = 100_000
        }]);
        AssertMissing([invoice], [first, second, internetFirst, internetFirst, wasteFirst, wasteSecond]);
        AssertMissing([invoice], [first, second, internetFirst, internetSecond, internetSecond, wasteFirst, wasteSecond]);
        AssertMissing([invoice], [first, second, internetFirst, wasteFirst, wasteSecond]);
        AssertMissing([invoice], [first, second, internetFirst, wasteFirst, wasteSecond,
            internetSecond with { Revision = invoice.Revision - 1 }]);
        AssertMissing([invoice], [first, second, internetFirst, internetSecond with { ServiceTypeId = wasteFirst.ServiceTypeId }]);
        AssertMissing([invoice], [first, second, internetFirst, wasteFirst, wasteSecond,
            internetSecond with { Details = internetSecond.Details with { UnitPrice = "120000.00" }, Amount = 60_000 }]);
    }

    private static (InvoiceLineEvidence, InvoiceLineEvidence) RentLines(InvoiceRow row) =>
        (new(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent, June, Change,
            new("0.5", InvoiceUnits.Month, "3000000.00", new(null, null)), 1_500_000),
         new(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent, Change, July,
            new("0.5", InvoiceUnits.Month, "3600000.00", new(null, null)), 1_800_000));

    private HandoverInvoices Project(InvoiceRow[] rows, InvoiceLineEvidence[] lines) =>
        FinalInvoiceSource.Project(invoice.RentalContractId, June, Terms, rows, lines);

    private void AssertMissing(InvoiceRow[] rows, InvoiceLineEvidence[] lines) =>
        Assert.Equal(Terms.Select(term => new FinalInvoiceEvidence(term, BillingState.Missing, string.Empty)),
            Project(rows, lines).Facts.FinalInvoices);
}
