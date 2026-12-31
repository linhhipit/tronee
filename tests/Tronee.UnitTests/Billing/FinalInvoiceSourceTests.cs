using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed partial class FinalInvoiceSourceTests
{
    private static readonly Guid Contract = Guid.NewGuid();
    private static readonly DateOnly April = new(2027, 4, 1);
    private static readonly BillingTermSlice Terms = new(Guid.NewGuid(), April, April.AddDays(14), 3_000_000, 2, 5);

    [Fact]
    public void Hand10_PaidFinalDoesNotHideAnEarlierUnpaidInvoiceBeingEdited()
    {
        var final = Invoice(April, InvoiceStatus.Paid);
        var earlier = Invoice(April.AddMonths(-2), InvoiceStatus.Unpaid) with { BillToUserId = Guid.NewGuid() };
        var zero = Invoice(April.AddMonths(-1), InvoiceStatus.NoPaymentRequired);
        var result = Project([final, zero, earlier with { EditingStartedAt = earlier.IssuedAt }]);
        Assert.True(result.HasOpenEdit);
        Assert.False(Project([final, zero, earlier]).HasOpenEdit);
        Assert.Equal(BillingState.Paid, Assert.Single(result.Facts.FinalInvoices).State);
        Assert.Equal([BillingState.Outstanding, BillingState.ValidZero], result.Facts.EarlierEffectiveInvoices);
        Assert.Equal([earlier.Id, zero.Id, final.Id], result.Evidence.Select(x => x.InvoiceId));
        Assert.Equal($"invoice/{final.Id:D}/revision/2", Assert.Single(result.Facts.FinalInvoices).EvidenceReference);
    }

    [Fact]
    public void Hand02_OnlyCurrentMatchingEvidenceCounts()
    {
        var final = Invoice(April, InvoiceStatus.Paid);
        var line = Line(final);
        var cancelled = final with { Id = Guid.NewGuid(), Status = InvoiceStatus.Cancelled };
        var other = final with { Id = Guid.NewGuid(), RentalContractId = Guid.NewGuid() };
        var paid = Project([cancelled, other, final, cancelled with { BillingMonth = April.AddMonths(-1) }]);
        Assert.Empty(paid.Facts.EarlierEffectiveInvoices);
        Assert.Equal(final.Id, Assert.Single(paid.Evidence).InvoiceId);
        Assert.Equal(BillingState.Paid, Assert.Single(paid.Facts.FinalInvoices).State);
        Assert.Empty(Project([final], []).Facts.FinalInvoices);

        foreach (var result in new[]
        {
            Project([]), Project([final, Invoice(April.AddMonths(1), InvoiceStatus.Unpaid)]),
            Project([cancelled]), Project([other]), Project([final with { PaidAt = null }]),
            Project([final with { BillToUserId = Guid.NewGuid() }]), Project([final with { BillingMonth = April.AddMonths(-1) }]),
            Project([final], lines: []), Project([final], lines: [line with { Revision = 1 }]),
            Project([final], lines: [line with { InvoiceId = other.Id }]),
            Project([final], lines: [line with { IssuedAt = line.IssuedAt.AddDays(-1) }]),
            Project([final], lines: [line with { Start = April.AddDays(1) }]),
            Project([final], lines: [line with { End = Terms.EndExclusive.AddDays(1) }]),
            Project([final], lines: [line with { Details = line.Details with { UnitPrice = "1.00" } }]),
            Project([final], lines: [line, line]), Project([final, other with { RentalContractId = Contract }]),
            Project([final with { Status = InvoiceStatus.NoPaymentRequired, PaidAt = null }], lines: [line])
        })
        {
            var missing = Assert.Single(result.Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }
    }

    [Fact]
    public void OneWeekCannotProveTwoSlicesOrAnUnrecordedTransfer()
    {
        var final = Invoice(April, InvoiceStatus.Paid);
        var cut = April.AddDays(7);
        foreach (var payer in new[] { Terms.BillToUserId, Guid.NewGuid() })
        {
            var result = Project([final], [Terms with { EndExclusive = cut }, Terms with { Start = cut, BillToUserId = payer }],
                [Week(final, April, cut)]);
            Assert.Equal(2, result.Facts.FinalInvoices.Count);
            Assert.All(result.Facts.FinalInvoices, x => Assert.Equal(BillingState.Missing, x.State));
        }
    }

    [Fact]
    public void SeparateInvoicesForTheTwoTenantsCannotProveTheFinalMonth()
    {
        var first = Terms with { EndExclusive = April.AddDays(7) };
        var second = Terms with { Start = first.EndExclusive, BillToUserId = Guid.NewGuid() };
        var a = Invoice(April, InvoiceStatus.Paid);
        var b = Invoice(April, InvoiceStatus.Unpaid) with { BillToUserId = second.BillToUserId, InvoiceNumber = "HD2704BCDEFGHJ" };
        var left = Week(a, first.Start, first.EndExclusive);
        var right = Week(b, second.Start, second.EndExclusive);
        var result = Project([b, a], [first, second], [right, left]);
        Assert.Equal(2, result.Evidence.Count);
        Assert.Equal(2, result.Facts.FinalInvoices.Count);
        Assert.All(result.Facts.FinalInvoices, x => Assert.Equal(BillingState.Missing, x.State));
        var projected = Terms with { BillToUserId = b.BillToUserId };
        Assert.Equal(BillingState.Missing, Assert.Single(Project([a, b], [projected], [left, right]).Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Outstanding, Assert.Single(Project([b], [projected]).Facts.FinalInvoices).State);
        var wrong = Project([a, b], [first, second], [left, right with { Start = April }]);
        Assert.Equal(BillingState.Missing, wrong.Facts.FinalInvoices[1].State);
    }

    [Theory]
    [InlineData(12, BillingState.Missing)]
    [InlineData(11, BillingState.Paid)]
    public void Hand02_RejectsTheUnissuableLastMonthWithoutOverflow(int month, BillingState expected)
    {
        var start = new DateOnly(9999, month, 1);
        var end = new DateOnly(9999, month, 30);
        var term = Terms with { Start = start, EndExclusive = end };
        var row = Invoice(start, InvoiceStatus.Paid) with
        {
            IssuedAt = new DateTimeOffset(9999, month, 30, 0, 0, 0, TimeSpan.Zero),
            PaidAt = new DateTimeOffset(9999, month, 30, 1, 0, 0, TimeSpan.Zero),
            DueDate = new DateOnly(9999, 12, month == 11 ? 5 : 31)
        };
        var rent = new InvoiceLineEvidence(row.Id, row.Revision, row.IssuedAt, row.DueDate, InvoiceItemType.Rent,
            start, end, new(month == 11 ? "0.9666666667" : "0.935483871", InvoiceUnits.Month, "3000000.00", new(null, null)),
            month == 11 ? 2_900_000 : 2_806_452);

        var result = FinalInvoiceSource.Project(Contract, start, [term], [row], [rent]);

        var final = Assert.Single(result.Facts.FinalInvoices);
        Assert.Equal(expected, final.State);
        Assert.Equal(expected == BillingState.Missing, string.IsNullOrEmpty(final.EvidenceReference));
    }

    private static InvoiceRow Invoice(DateOnly month, InvoiceStatus status) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = $"HD{month:yyMM}ABCDEFGH",
        RentalContractId = Contract,
        BillToUserId = Terms.BillToUserId,
        BillingMonth = month,
        Status = status,
        DueDate = status == InvoiceStatus.NoPaymentRequired ? null : new DateOnly(2027, 5, 5),
        Revision = 2,
        IssuedAt = new DateTimeOffset(2027, 5, 1, 0, 0, 0, TimeSpan.Zero),
        PaidAt = status == InvoiceStatus.Paid ? new DateTimeOffset(2027, 5, 2, 0, 0, 0, TimeSpan.Zero) : null
    };

    private static InvoiceLineEvidence Week(InvoiceRow invoice, DateOnly start, DateOnly end) =>
        new(invoice.Id, invoice.Revision, invoice.IssuedAt, invoice.DueDate, InvoiceItemType.Rent,
            start, end, new("0.2333333333", InvoiceUnits.Month, "3000000.00", new(null, null)), 700_000);

    private static InvoiceLineEvidence Line(InvoiceRow invoice) =>
        new(invoice.Id, invoice.Revision, invoice.IssuedAt, invoice.DueDate, InvoiceItemType.Rent,
            invoice.BillingMonth, invoice.BillingMonth == April ? Terms.EndExclusive : invoice.BillingMonth.AddMonths(1),
            new(invoice.BillingMonth == April ? "0.4666666667" : "1", InvoiceUnits.Month, "3000000.00", new(null, null)),
            invoice.BillingMonth == April ? 1_400_000 : invoice.Status == InvoiceStatus.NoPaymentRequired ? 0 : 3_000_000);

    private static HandoverInvoices Project(InvoiceRow[] invoices, BillingTermSlice[]? terms = null,
        InvoiceLineEvidence[]? lines = null) =>
        FinalInvoiceSource.Project(Contract, April, terms ?? [Terms], invoices, lines ?? invoices.Select(Line).ToArray());
}
