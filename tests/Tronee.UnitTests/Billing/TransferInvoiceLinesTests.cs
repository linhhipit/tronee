using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed class TransferInvoiceLinesTests
{
    private static readonly DateOnly June = new(2027, 6, 1);
    private static readonly DateOnly Start = new(2027, 6, 7);
    private static readonly DateOnly PriceChange = new(2027, 6, 19);
    private static readonly DateOnly July = new(2027, 7, 1);
    private static readonly DateTimeOffset Now = new(2027, 7, 3, 3, 0, 0, TimeSpan.Zero);
    private static readonly Guid ContractId = Guid.NewGuid();
    private static readonly Guid PayerB = Guid.NewGuid();

    private readonly InvoiceRow paid = new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "HD2706ABCDEFGH",
        RentalContractId = ContractId,
        BillToUserId = PayerB,
        BillingMonth = June,
        Revision = 2,
        Status = InvoiceStatus.Paid,
        DueDate = new(2027, 7, 5),
        CreatedAt = Now.AddDays(-2),
        IssuedAt = Now.AddDays(-2).AddHours(1),
        PaidAt = Now.AddDays(-1)
    };

    [Fact]
    public void OnePaidRevisionCoversBothPricesForThePayerAtMonthEnd()
    {
        var (first, second) = RentLines(paid);
        Assert.True(Covers(paid, second, first));
        Assert.False(Covers(paid with { BillToUserId = Guid.NewGuid() }, first, second));
        Assert.False(Covers(paid, first, second with { Revision = 1 }));
        Assert.False(Covers(paid, first));

        var firstService = first with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("0.4", InvoiceUnits.Month, "30000.00", new(null, null)),
            Amount = 12_000
        };
        var secondService = firstService with { Start = PriceChange, End = July };

        Assert.True(Covers(paid, first, second, secondService, firstService));
        Assert.False(Covers(paid, first, second, firstService));
        Assert.False(Covers(paid, first, second, firstService, firstService));
        Assert.False(Covers(paid, first, second, firstService, secondService with { ServiceTypeId = Guid.NewGuid() }));
    }

    [Fact]
    public void EachPriceMustMatchItsOwnTwelveDaysEvenWhenTheTotalIsRight()
    {
        var (first, second) = RentLines(paid);
        Assert.False(Covers(paid,
            first with { Details = second.Details, Amount = second.Amount },
            second with { Details = first.Details, Amount = first.Amount }));
    }

    [Fact]
    public void RejectsAnIncorrectTotalOrAnIncorrectAllocationOfTheRightTotal()
    {
        var (first, second) = RentLines(paid);
        var inflated = second with { Amount = second.Amount + 1 };
        Assert.False(Covers(paid, first, inflated));
        Assert.False(Covers(paid, first with { Amount = first.Amount - 1 }, inflated));
    }

    [Fact]
    public void UnpaidOrOpenForEditingBlocksTransfer()
    {
        var (first, second) = RentLines(paid);
        Assert.False(Covers(paid with { Status = InvoiceStatus.Unpaid, PaidAt = null }, first, second));
        Assert.False(Covers(paid with { EditingStartedAt = paid.IssuedAt.AddMinutes(5) }, first, second));
    }

    [Fact]
    public void PaymentCannotPrecedeTheCurrentIssueOrFollowTheCheck()
    {
        var (first, second) = RentLines(paid);
        Assert.False(Covers(paid with { PaidAt = paid.IssuedAt.AddSeconds(-1) }, first, second));
        Assert.False(Covers(paid with { PaidAt = Now.AddSeconds(1) }, first, second));
    }

    [Fact]
    public void NoPaymentRequiredNeedsARealZeroBalanceWithoutPayment()
    {
        var zero = paid with { Status = InvoiceStatus.NoPaymentRequired, PaidAt = null, DueDate = null };
        var (first, second) = RentLines(zero);
        var discount = new InvoiceLineEvidence(zero.Id, zero.Revision, zero.IssuedAt, null,
            InvoiceItemType.Deduction, Start, July, new("1", "", "-2640000.00", new(null, null)), -2_640_000);

        Assert.True(Covers(zero, first, second, discount));
        Assert.False(Covers(zero, first, second));
        Assert.False(Covers(zero, first with { Amount = 0 }, second with { Amount = 0 }));
        Assert.False(Covers(zero with { PaidAt = paid.PaidAt }, first, second, discount));
    }

    private static (InvoiceLineEvidence, InvoiceLineEvidence) RentLines(InvoiceRow row) =>
        (new(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent, Start, PriceChange,
            new("0.4", InvoiceUnits.Month, "3000000.00", new(null, null)), 1_200_000),
         new(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent, PriceChange, July,
            new("0.4", InvoiceUnits.Month, "3600000.00", new(null, null)), 1_440_000));

    private static bool Covers(InvoiceRow row, params InvoiceLineEvidence[] lines) =>
        TransferInvoiceEvidence.Covers(ContractId, Start, July, Now, TermsForMonth, [row], lines);

    private static IReadOnlyList<BillingTermSlice> TermsForMonth(DateOnly month)
    {
        Assert.Equal(June, month);
        return
        [
            new(PayerB, Start, PriceChange, 3_000_000, 2, 5),
            new(PayerB, PriceChange, July, 3_600_000, 2, 5)
        ];
    }
}
