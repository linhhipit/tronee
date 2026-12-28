using System.Globalization;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments;
using Tronee.Api.Features.Payments.Domain;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Payments;

public sealed class SimulatedInvoiceCommissionRentTests
{
    private static readonly DateOnly April = new(2026, 4, 1);
    private static readonly DateTimeOffset Issued = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Paid = Issued.AddDays(1);
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid property = Guid.NewGuid();
    private readonly CommissionSimulator ledger = new();
    private readonly Header issue = new(Guid.NewGuid(), "HD2604ABCDEFGH", Guid.NewGuid(), Guid.NewGuid(),
        April, Issued.AddHours(-1), 2, Guid.NewGuid(), Issued, new(2026, 5, 7));

    private InvoiceItemRow Rent(int start, int end, decimal price, decimal display) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceId = issue.InvoiceId,
        Revision = 2,
        ItemType = InvoiceItemType.Rent,
        DescriptionSnapshot = "Rent",
        PeriodStart = April.AddDays(start),
        PeriodEnd = April.AddDays(end),
        Details = new(new ExactNumber(end - start, 30).ToDecimalText(10), InvoiceUnits.Month,
            price.ToString("0.00", CultureInfo.InvariantCulture), new(null, null)),
        Amount = display
    };

    private InvoiceBasis Basis(params InvoiceItemRow[] rows)
    {
        var invoice = new InvoiceRow
        {
            Id = issue.InvoiceId,
            InvoiceNumber = issue.InvoiceNumber,
            RentalContractId = issue.RentalContractId,
            BillToUserId = issue.BillToUserId,
            BillingMonth = April,
            CreatedAt = issue.CreatedAt,
            IssuedAt = Issued,
            Revision = 2,
            DueDate = issue.DueDate
        };
        var revision = new InvoiceRevisionRow
        {
            InvoiceId = issue.InvoiceId,
            Revision = 2,
            IssuedAt = Issued,
            IssuedByUserId = issue.IssuedByUserId,
            DueDate = issue.DueDate
        };
        var snapshot = IssueSnapshot.Capture(invoice, revision, rows);
        var basis = Verify(snapshot, invoice with { Status = InvoiceStatus.Paid, PaidAt = Paid }, revision, rows);
        Assert.NotNull(basis);
        return basis;
    }

    private RentPaymentSimulator Collect(int count)
    {
        var invoice = new SimulatedRentInvoice(new(issue.InvoiceId, 2), owner, SimulatedInvoiceStatus.Unpaid,
            10, count, Issued, null, issue.BillToUserId);
        var payments = new RentPaymentSimulator([invoice]);
        Assert.True(payments.ConfirmCash(new(owner, true), new(Guid.NewGuid(), invoice.Key, 10), Paid).NewlyRecognized);
        return payments;
    }

    private CommissionRecognitionResult Record(RentPaymentSimulator payments, InvoiceBasis basis,
        SimulatedRentTerms? terms)
    {
        var facts = new CommissionInvoice(issue.InvoiceId, 2, owner, property, April, issue.DueDate,
            Issued, CommissionContractOrigin.Marketplace, CommissionInvoiceState.Paid, true);
        var history = new SimulatedCommissionIssue(issue, owner, property, facts.Origin, (null, property), terms);
        return SimulatedInvoiceCommission.Recognize(payments, ledger, facts, issue, basis, history, (null, property), Paid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Q12SameDisplayedTotalCannotHideChangedContractPrices(bool split)
    {
        var payments = Collect(split ? 2 : 1);
        var changed = split ? Basis(Rent(0, 15, 12, 6), Rent(15, 30, 8, 4)) : Basis(Rent(0, 30, 9.99m, 10));
        var valid = split ? Basis(Rent(15, 30, 12, 6), Rent(0, 15, 8, 4)) : Basis(Rent(0, 30, 10, 10));
        var terms = split ? Pin(Slice(0, 15, 8), Slice(15, 30, 12)) : Pin(Slice(0, 30, 10));
        var wrong = split ? Pin(Slice(0, 15, 12), Slice(15, 30, 8)) : Pin(Slice(0, 30, 9.99m));
        var review = new CommissionRecognitionResult(CommissionRecognitionStatus.Review);
        Assert.Equal(review, Record(payments, changed, terms));
        Assert.Equal(review, Record(payments, valid, wrong));
        var first = Record(payments, valid, terms);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(new ExactNumber(1, 2), first.Contribution!.ExactFee);
        Assert.Equal(review, Record(payments, changed, terms));
        Assert.Equal(review, Record(payments, valid, wrong));
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(payments, valid, terms));
        var statement = ledger.Close(new(owner, April.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Same(first.Contribution, Assert.Single(statement.Lines).Source);
    }

    private BillingTermSlice Slice(int start, int end, decimal price) =>
        new(issue.BillToUserId, April.AddDays(start), April.AddDays(end), price, 1, 7);

    private SimulatedRentTerms? Pin(params BillingTermSlice[] slices) => SimulatedRentTerms.Capture(issue, slices);

    [Fact]
    public void Q12RentReplayBindsEqualAmountsToLineIdsRegardlessOfOrder()
    {
        var payments = Collect(2);
        var early = Rent(0, 15, 10, 5);
        var late = Rent(15, 30, 10, 5);
        var first = Record(payments, Basis(early, late), Pin(Slice(0, 15, 10), Slice(15, 30, 10)));
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);

        var swapped = Basis(early with { Id = late.Id }, late with { Id = early.Id });
        Assert.Equal(CommissionRecognitionStatus.Review,
            Record(payments, swapped, Pin(Slice(0, 15, 10), Slice(15, 30, 10))).Status);
        var replay = Record(payments, Basis(late with { }, early with { }), Pin(Slice(15, 30, 10), Slice(0, 15, 10)));
        Assert.Equal(CommissionRecognitionStatus.Replay, replay.Status);
        Assert.Same(first.Contribution, replay.Contribution);
    }

    [Fact]
    public async Task Q12CompetingRentPeriodsKeepOnlyTheFirstSource()
    {
        var payments = Collect(1);
        var full = Rent(0, 30, 10, 10);
        var half = Rent(0, 15, 20, 10) with { Id = full.Id };
        CommissionRecognitionResult Submit(bool whole) => whole
            ? Record(payments, Basis(full), Pin(Slice(0, 30, 10)))
            : Record(payments, Basis(half), Pin(Slice(0, 15, 20)));

        using var start = new Barrier(2);
        Task<CommissionRecognitionResult> Compete(bool whole) => Task.Factory.StartNew(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            return Submit(whole);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var results = await Task.WhenAll(Compete(true), Compete(false));
        var winner = Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Recorded);
        Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Review);
        var fullWon = results[0] == winner;
        Assert.Equal(CommissionRecognitionStatus.Review, Submit(!fullWon).Status);
        Assert.Equal(winner with { Status = CommissionRecognitionStatus.Replay }, Submit(fullWon));
        var statement = ledger.Close(new(owner, April.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Same(winner.Contribution, Assert.Single(statement.Lines).Source);
        Assert.Equal(new ExactNumber(1, 2), winner.Contribution!.ExactFee);
    }

    [Fact]
    public void Q12ChangedRentWithSameExactAmountRequiresReviewEvenAfterClose()
    {
        var payments = Collect(1);
        var original = Rent(0, 30, 10, 10);
        var changed = Rent(0, 15, 20, 10) with { Id = original.Id };
        var first = Record(payments, Basis(original), Pin(Slice(0, 30, 10)));
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(new ExactNumber(1, 2), first.Contribution!.ExactFee);

        void CheckReplay()
        {
            var conflict = Record(payments, Basis(changed), Pin(Slice(0, 15, 20)));
            Assert.Equal(CommissionRecognitionStatus.Review, conflict.Status);
            Assert.Null(conflict.Contribution);
            var replay = Record(payments, Basis(original with { }), Pin(Slice(0, 30, 10)));
            Assert.Equal(CommissionRecognitionStatus.Replay, replay.Status);
            Assert.Same(first.Contribution, replay.Contribution);
        }

        CheckReplay();
        var period = new CommissionPeriod(owner, April.AddMonths(1));
        var statement = ledger.Close(period, Issued.AddMonths(1)).Statement!;
        Assert.Same(first.Contribution, Assert.Single(statement.Lines).Source);
        CheckReplay();
        Assert.Same(statement, ledger.Close(period, Issued.AddMonths(1)).Statement);
    }

    [Fact]
    public void Q12RequiresTermsForThisExactIssueEvenOnReplay()
    {
        var basis = Basis(Rent(0, 30, 10, 10));
        var payments = Collect(1);
        var slice = Slice(0, 30, 10);
        Header[] wrong =
        [
            issue with { InvoiceId = Guid.NewGuid() },
            issue with { RentalContractId = Guid.NewGuid() },
            issue with { Revision = 1 },
            issue with { IssuedAt = Issued.AddTicks(-1) },
            issue with { BillToUserId = Guid.NewGuid() },
            issue with { BillingMonth = April.AddMonths(1) }
        ];
        void Reject()
        {
            Assert.Equal(CommissionRecognitionStatus.Review, Record(payments, basis, null).Status);
            foreach (var header in wrong)
            {
                var otherTerms = SimulatedRentTerms.Capture(header, [slice with
                {
                    BillToUserId = header.BillToUserId,
                    Start = header.BillingMonth,
                    EndExclusive = header.BillingMonth.AddMonths(1)
                }]);
                Assert.NotNull(otherTerms);
                Assert.Equal(CommissionRecognitionStatus.Review, Record(payments, basis, otherTerms).Status);
            }
        }

        Reject();
        var terms = Pin(slice);
        var first = Record(payments, basis, terms);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Reject();
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(payments, basis, terms));
    }

    [Fact]
    public void Q12RejectsAmbiguousOrInvalidContractSources()
    {
        var first = Slice(0, 15, 10);
        Assert.Null(SimulatedRentTerms.Capture(issue, null));
        Assert.Null(Pin());
        Assert.Null(Pin(null!));
        Assert.Null(Pin(first, Slice(15, 30, 10) with { BillToUserId = Guid.NewGuid() }));
        Assert.Null(Pin(first, first));
        Assert.Null(Pin(first, Slice(16, 30, 10)));
        Assert.Null(Pin(first, Slice(14, 30, 10)));
        Assert.Null(Pin(Slice(-1, 15, 10)));
        Assert.Null(Pin(Slice(15, 31, 10)));
        Assert.Null(Pin(Slice(1, 1, 10)));
        Assert.Null(Pin(Slice(2, 1, 10)));
        foreach (decimal price in new[] { -1m, 0m, 9.999m, 1_000_000_000_000m })
            Assert.Null(Pin(Slice(0, 30, price)));
        Assert.NotNull(Pin(Slice(0, 30, 999_999_999_999.99m)));
    }

    [Fact]
    public void Q12PreservesEachBoundaryEvenAtTheSameRateAndFreezesTheInput()
    {
        var payments = Collect(2);
        var basis = Basis(Rent(15, 30, 10, 5), Rent(0, 15, 10, 5));
        List<BillingTermSlice> input = [Slice(15, 30, 10), Slice(0, 15, 10)];
        var pinned = SimulatedRentTerms.Capture(issue, input);
        input[0] = Slice(15, 30, 12);
        input.Clear();
        var review = new CommissionRecognitionResult(CommissionRecognitionStatus.Review);
        Assert.Equal(review, Record(payments, basis, Pin(Slice(0, 30, 10))));
        Assert.Equal(review, Record(payments, basis, Pin(Slice(0, 15, 10))));
        Assert.Equal(review, Record(payments, basis, Pin(Slice(0, 14, 10), Slice(14, 30, 10))));
        Assert.Equal(review, Record(payments, Basis(Rent(0, 15, 10, 5), Rent(0, 15, 10, 5)), pinned));
        Assert.Equal(review, Record(Collect(1), Basis(Rent(0, 30, 10, 10)), pinned));
        Assert.Equal(review, Record(payments, Basis(Rent(0, 14, 10, 5), Rent(15, 30, 10, 5)), pinned));
        Assert.Equal(review, Record(payments, Basis(Rent(0, 16, 10, 5), Rent(15, 30, 10, 5)), pinned));
        var first = Record(payments, basis, pinned);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(payments, basis, pinned));
    }

    [Fact]
    public void Q12PartialPeriodCannotMoveEvenWhenDaysAndExactMoneyMatch()
    {
        var payments = Collect(1);
        var basis = Basis(Rent(0, 14, 21, 10));
        var shifted = Pin(Slice(1, 15, 21));
        Assert.Equal(CommissionRecognitionStatus.Review,
            Record(payments, basis, Pin(Slice(0, 14, 21), Slice(14, 30, 21))).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(payments, basis, shifted).Status);
        var terms = Pin(Slice(0, 14, 21));
        var first = Record(payments, basis, terms);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(new ExactNumber(49, 5), first.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(49, 100), first.Contribution.ExactFee);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(payments, basis, shifted).Status);
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(payments, basis, terms));
    }
}
