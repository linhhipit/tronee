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
