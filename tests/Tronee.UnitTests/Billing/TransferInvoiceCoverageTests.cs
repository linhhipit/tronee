using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed class TransferInvoiceCoverageTests
{
    private static readonly Guid Contract = Guid.NewGuid();
    private static readonly Guid Payer = Guid.NewGuid();
    private static readonly DateOnly June = new(2027, 6, 1);
    private static readonly DateOnly MoveIn = new(2027, 6, 16);
    private static readonly DateOnly July = June.AddMonths(1);
    private static readonly DateOnly August = July.AddMonths(1);
    private static readonly DateOnly LeaseEnd = new(2028, 6, 16);
    private static readonly DateTimeOffset JulyMidnight = new(2027, 6, 30, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset JulyThird = JulyMidnight.AddDays(2);

    [Fact]
    public void PaidJuneAndAugustCannotCoverMissingJuly()
    {
        var now = new DateTimeOffset(2027, 9, 3, 3, 0, 0, TimeSpan.Zero);
        var june = Paid(June);
        var july = Paid(July);
        var august = Paid(August);
        var unrelated = july with { RentalContractId = Guid.NewGuid() };

        Assert.False(Covers(now, [august, june]));
        Assert.False(Covers(now, [august, unrelated, june]));
        Assert.True(Covers(now, [august, july, june]));
        Assert.False(Covers(now, [august, july, june], [Rent(august), Rent(june)]));
    }

    [Fact]
    public void MiddleMonthNeedsItsOwnPayerPriceAndCurrentRevision()
    {
        var now = new DateTimeOffset(2027, 9, 3, 3, 0, 0, TimeSpan.Zero);
        var june = Paid(June);
        var july = Paid(July) with { Revision = 2 };
        var august = Paid(August);
        var line = Rent(july);
        var prior = line with { Revision = 1 };
        var wrongPrice = line with { Amount = 3_100_000, Details = line.Details with { UnitPrice = "3100000.00" } };

        Assert.False(Covers(now, [june, july with { BillToUserId = Guid.NewGuid() }, august]));
        Assert.False(Covers(now, [june, july, august], [Rent(june), prior, Rent(august)]));
        Assert.False(Covers(now, [june, july, august], [Rent(june), prior, wrongPrice, Rent(august)]));
        Assert.True(Covers(now, [june, july, august], [Rent(june), prior, line, Rent(august)]));
    }

    [Fact]
    public void FirstMonthRequiresOnlyTheFifteenRentedDays()
    {
        var june = Paid(June);
        var fullMonth = Rent(june) with
        {
            Start = June,
            Details = new("1", InvoiceUnits.Month, "3000000.00", new(null, null)),
            Amount = 3_000_000
        };

        Assert.True(Covers(JulyThird, [june]));
        Assert.False(Covers(JulyThird, [june], [fullMonth]));
        Assert.False(Covers(JulyThird, [june], [Rent(june) with { Amount = 1_499_999 }]));
    }

    [Fact]
    public void JuneBecomesRequiredAtVietnamMidnightEvenThoughUtcIsStillJune()
    {
        var june = Paid(June) with { PaidAt = JulyMidnight };

        Assert.True(Covers(JulyMidnight.AddSeconds(-1), []));
        Assert.False(Covers(JulyMidnight, []));
        Assert.True(Covers(JulyMidnight, [june]));
    }

    [Fact]
    public void AShortLeaseNeedsItsOnlyInvoiceAtTheExclusiveEndInVietnam()
    {
        var end = new DateOnly(2027, 6, 25);
        var midnight = new DateTimeOffset(2027, 6, 25, 0, 0, 0, TimeSpan.FromHours(7));
        var row = Paid(June) with { CreatedAt = midnight, IssuedAt = midnight, PaidAt = midnight };
        var rent = Rent(row) with
        {
            End = end,
            Details = new("0.3", InvoiceUnits.Month, "3000000.00", new(null, null)),
            Amount = 900_000
        };

        Assert.True(Check(midnight.AddTicks(-1), [], []));
        Assert.False(Check(midnight.AddTicks(-1), [row], [rent]));
        Assert.False(Check(midnight, [], []));
        Assert.True(Check(midnight, [row], [rent]));
        Assert.True(Check(midnight.ToUniversalTime(), [row], [rent]));
        Assert.False(Check(midnight, [row], [Rent(row)]));

        bool Check(DateTimeOffset now, InvoiceRow[] rows, InvoiceLineEvidence[] lines) =>
            TransferInvoiceEvidence.Covers(Contract, MoveIn, end, now,
                month => month == June ? [new(Payer, MoveIn, end, 3_000_000, 2, 5)] : [], rows, lines);
    }

    [Fact]
    public void PaidInvoiceForOpenMonthIsUnexpectedEvenWithPastTimestamps()
    {
        var june = Paid(June);
        var earlyJuly = Paid(July) with
        {
            CreatedAt = JulyMidnight,
            IssuedAt = JulyMidnight,
            PaidAt = JulyThird
        };

        Assert.True(Covers(JulyThird, [june]));
        Assert.False(Covers(JulyThird, [june, earlyJuly]));
        Assert.False(Covers(JulyThird, [june, Paid(June.AddMonths(-1))]));
    }

    [Fact]
    public void CancelledInvoiceDoesNotCoverJuneOrBlockItsReplacement()
    {
        var cancelled = Paid(June) with
        {
            Status = InvoiceStatus.Cancelled,
            PaidAt = null,
            CancelledAt = JulyMidnight.AddHours(1),
            CancellationReason = "Incorrect meter reading"
        };
        var replacement = Paid(June) with
        {
            InvoiceNumber = "HD2706BCDEFGHJ",
            CreatedAt = JulyMidnight.AddHours(2),
            IssuedAt = JulyMidnight.AddHours(2)
        };

        Assert.False(Covers(JulyThird, [cancelled]));
        Assert.True(Covers(JulyThird, [cancelled, replacement]));
    }

    [Fact]
    public void SecondEffectiveInvoiceConflictsEvenWhenAddressedToAnotherPayer()
    {
        var june = Paid(June);
        var duplicate = Paid(June) with { InvoiceNumber = "HD2706BCDEFGHJ" };
        var otherPayer = duplicate with { BillToUserId = Guid.NewGuid() };

        Assert.False(Covers(JulyThird, [june, duplicate]));
        Assert.False(Covers(JulyThird, [june, otherPayer]));
        Assert.False(Covers(JulyThird, [otherPayer]));
        Assert.True(Covers(JulyThird, [june, duplicate with { RentalContractId = Guid.NewGuid() }]));
    }

    [Fact]
    public void NoPaymentRequiredNeedsEvidenceOfZeroBalance()
    {
        var june = Paid(June);
        var zero = june with { Status = InvoiceStatus.NoPaymentRequired, PaidAt = null, DueDate = null };
        var rent = Rent(zero);
        var deduction = rent with
        {
            Type = InvoiceItemType.Deduction,
            Details = new("1", "", "-1500000.00", new(null, null)),
            Amount = -1_500_000
        };

        Assert.True(Covers(JulyThird, [zero], [rent, deduction]));
        Assert.False(Covers(JulyThird, [zero]));
        Assert.False(Covers(JulyThird, [june with { Status = InvoiceStatus.Unpaid, PaidAt = null }]));
    }

    [Fact]
    public void CreationIssueAndPaymentMustFallBetweenPeriodEndAndNowInOrder()
    {
        var june = Paid(June);
        var early = JulyMidnight.AddSeconds(-1);
        var late = JulyThird.AddSeconds(1);

        Assert.False(Covers(JulyThird, [june with { CreatedAt = early }]));
        Assert.False(Covers(JulyThird, [june with { IssuedAt = early }]));
        Assert.False(Covers(JulyThird, [june with { PaidAt = early }]));
        Assert.False(Covers(JulyThird, [june with { CreatedAt = late }]));
        Assert.False(Covers(JulyThird, [june with { IssuedAt = late }]));
        Assert.False(Covers(JulyThird, [june with { PaidAt = late }]));
    }

    private static bool Covers(DateTimeOffset now, InvoiceRow[] rows, InvoiceLineEvidence[]? lines = null) =>
        TransferInvoiceEvidence.Covers(Contract, MoveIn, LeaseEnd, now, TermsForMonth,
            rows, lines ?? rows.Select(Rent).ToArray());

    private static IReadOnlyList<BillingTermSlice> TermsForMonth(DateOnly month)
    {
        Assert.Equal(1, month.Day);
        if (month < June || month >= LeaseEnd) return [];
        return [new(Payer, month == June ? MoveIn : month, month.AddMonths(1), 3_000_000, 2, 5)];
    }

    private static InvoiceRow Paid(DateOnly month)
    {
        var next = month.AddMonths(1);
        var issued = new DateTimeOffset(next.Year, next.Month, 1, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        return new()
        {
            Id = Guid.NewGuid(),
            RentalContractId = Contract,
            BillToUserId = Payer,
            InvoiceNumber = $"HD{month:yyMM}ABCDEFGH",
            BillingMonth = month,
            Revision = 1,
            Status = InvoiceStatus.Paid,
            DueDate = next.AddDays(4),
            CreatedAt = issued,
            IssuedAt = issued,
            PaidAt = issued.AddDays(1)
        };
    }

    private static InvoiceLineEvidence Rent(InvoiceRow row)
    {
        var first = row.BillingMonth == June;
        return new(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent,
            first ? MoveIn : row.BillingMonth, row.BillingMonth.AddMonths(1),
            new(first ? "0.5" : "1", InvoiceUnits.Month, "3000000.00", new(null, null)),
            first ? 1_500_000 : 3_000_000);
    }
}
