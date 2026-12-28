using System.Globalization;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments;
using Tronee.Api.Features.Payments.Domain;
using static Tronee.Api.Features.Billing.Domain.InvoiceItemType;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Payments;

public sealed class SimulatedInvoiceCommissionTests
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

    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Paid = Issued.AddDays(1);
    private static readonly InvoiceRow PaidInvoice = Invoice with { Status = InvoiceStatus.Paid, PaidAt = Paid };
    private static readonly Header Expected = new(Invoice.Id, Invoice.InvoiceNumber, Invoice.RentalContractId,
        Invoice.BillToUserId, Month, Invoice.CreatedAt, 2, Revision.IssuedByUserId, Issued, new(2026, 2, 7));
    private static readonly Guid Property = Guid.NewGuid();
    private static readonly (Guid? RoomId, Guid? RentalPropertyId) Target = (Guid.NewGuid(), null);
    private static readonly SimulatedCommissionIssue History = new(Expected, Owner, Property,
        CommissionContractOrigin.Marketplace, Target, Terms(Expected, 100));

    private static SimulatedRentTerms? Terms(Header header, decimal price, int days = 31) =>
        SimulatedRentTerms.Capture(header, [new(Invoice.BillToUserId, Month, Month.AddDays(days), price, 1, 7)]);

    private static readonly CommissionInvoice Facts = new(Invoice.Id, 2, Owner, Property, Month,
        Expected.DueDate, Issued, CommissionContractOrigin.Marketplace, CommissionInvoiceState.Paid, true);

    private static SimulatedRentInvoice Published(long total, int count) =>
        new(new(Invoice.Id, 2), Owner, SimulatedInvoiceStatus.Unpaid, total, count, Issued,
            new(Owner, Guid.NewGuid(), Guid.NewGuid(), "sim_invoice"), Invoice.BillToUserId);

    private static RentPaymentSimulator Collect(SimulatedRentInvoice rent)
    {
        var payments = new RentPaymentSimulator([rent]);
        Assert.True(payments.ConfirmCash(new(Owner, true), new(Guid.NewGuid(), rent.Key, rent.FinalVnd!.Value), Paid).NewlyRecognized);
        return payments;
    }

    private static InvoiceBasis VerifiedBasis(Header header, params InvoiceItemRow[] items)
    {
        var invoice = Invoice with
        {
            RentalContractId = header.RentalContractId,
            InvoiceNumber = header.InvoiceNumber,
            CreatedAt = header.CreatedAt
        };
        var revision = Revision with { IssuedByUserId = header.IssuedByUserId };
        var basis = Verify(IssueSnapshot.Capture(invoice, revision, items),
            invoice with { Status = InvoiceStatus.Paid, PaidAt = Paid }, revision, items);
        Assert.NotNull(basis);
        Assert.Equal(header, basis.Invoice);
        return basis;
    }

    [Fact]
    public async Task Q12CurrentPaymentCannotLeakAcrossCompetingReadsOfOneIssue()
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        var changed = PaidInvoice with { PaidAt = Paid.AddTicks(-1) };
        CommissionRecognitionResult Record(InvoiceRow row) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected,
                Verify(issued, row, Revision, items), History, Target, Paid);

        var results = await Race(Record, PaidInvoice, changed);
        Assert.Equal(CommissionRecognitionStatus.Recorded, results[0].Status);
        Assert.Equal(CommissionRecognitionStatus.Review, results[1].Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(changed).Status);
        Assert.Equal(results[0] with { Status = CommissionRecognitionStatus.Replay }, Record(PaidInvoice));
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Equal(5, statement.AmountVnd);
        Assert.Same(results[0].Contribution, Assert.Single(statement.Lines).Source);
    }

    [Theory]
    [InlineData(false, "unpaid")]
    [InlineData(false, "unpaidWithTime")]
    [InlineData(false, "missing")]
    [InlineData(false, "tick")]
    [InlineData(true, "unpaid")]
    [InlineData(true, "missing")]
    [InlineData(true, "tick")]
    [InlineData(true, "verification")]
    public void Q12CurrentPaymentMustMatchBeforeRecordingAndReplay(bool bank, string mismatch)
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var published = Published(100, 1);
        var verified = Paid.AddHours(2);
        var payments = bank ? new RentPaymentSimulator([published]) : Collect(published);
        if (bank)
        {
            Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(published.Key, Invoice.BillToUserId, Issued).Status);
            Assert.True(payments.ObserveTransfer(new("sim_event", published.Key,
                new("sim_tx", published.Destination!, 100, "VND", SimulatedTransferDirection.Incoming, Paid),
                verified, true)).NewlyRecognized);
        }

        var ledger = new CommissionSimulator();
        var current = PaidInvoice with { PaidAt = Paid.ToOffset(TimeSpan.FromHours(7)) };
        var wrong = mismatch switch
        {
            "unpaid" => Invoice,
            "unpaidWithTime" => Invoice with { PaidAt = Paid },
            "missing" => current with { PaidAt = null },
            "tick" => current with { PaidAt = Paid.AddTicks(1) },
            "verification" => current with { PaidAt = verified },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var valid = Verify(issued, current, Revision, items);
        var invalid = Verify(issued, wrong, Revision, items);
        if (mismatch is "missing" or "unpaidWithTime")
            Assert.Null(invalid);
        else
            Assert.NotNull(invalid);
        CommissionRecognitionResult Record(InvoiceBasis? basis) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected, basis, History, Target, verified);

        var review = new CommissionRecognitionResult(CommissionRecognitionStatus.Review);
        Assert.Equal(review, Record(invalid));
        var first = Record(valid);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(Paid, first.Contribution!.Evidence.TransactionAt);
        Assert.Equal(review, Record(Verify(issued, wrong, Revision, items)));
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(valid));
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Equal(5, statement.AmountVnd);
        Assert.Same(first.Contribution, Assert.Single(statement.Lines).Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Q12WrongFirstPropertyOrOriginCannotClaimProof(bool wrongProperty)
    {
        var basis = VerifiedBasis(Expected, Line(Rent, 100));
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        var wrong = wrongProperty
            ? Facts with { PropertyId = Guid.NewGuid() }
            : Facts with { Origin = CommissionContractOrigin.LandlordNative };
        CommissionRecognitionResult Record(CommissionInvoice facts) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, Expected, basis, History, Target, Paid);

        Assert.Equal(CommissionRecognitionStatus.Review, Record(wrong).Status);
        var first = Record(Facts);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(Facts, first.Contribution!.Invoice);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(wrong).Status);
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(Facts));
    }

    [Fact]
    public void Q12RequiresIndependentHistoryForTheExactIssueBeforeRecording()
    {
        var rent = Line(Rent, 100);
        var basis = VerifiedBasis(Expected, rent);
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(SimulatedCommissionIssue? history) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected, basis, history, Target, Paid).Status;

        var other = Expected with { RentalContractId = Guid.NewGuid() };
        Header[] mismatches =
        [
            Expected with { InvoiceId = Guid.NewGuid() },
            Expected with { Revision = 1 },
            other,
            Expected with { BillToUserId = Guid.NewGuid() },
            Expected with { IssuedAt = Issued.AddTicks(1) },
            Expected with { IssuedByUserId = Owner },
            Expected with { CreatedAt = Expected.CreatedAt.AddTicks(1) },
            Expected with { BillingMonth = Month.AddMonths(1) },
            Expected with { DueDate = Expected.DueDate.AddDays(1) },
            Expected with { InvoiceNumber = "HD2601ABCDEFGJ" }
        ];
        foreach (var header in mismatches)
            Assert.Equal(CommissionRecognitionStatus.Review, Record(History with { Header = header }));

        Assert.Equal(CommissionRecognitionStatus.Review, Record(null));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(History with { Origin = null }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(History with { Origin = CommissionContractOrigin.External }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(History with { LandlordId = Revision.IssuedByUserId }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(History with { PropertyId = Guid.NewGuid() }));
        var unknown = (CommissionContractOrigin)99;
        Assert.Equal(CommissionRecognitionStatus.Review, SimulatedInvoiceCommission.Recognize(
            payments, ledger, Facts with { Origin = unknown }, Expected, basis, History with { Origin = unknown },
            Target, Paid).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, SimulatedInvoiceCommission.Recognize(
            payments, ledger, Facts, other, VerifiedBasis(other, rent), History, Target, Paid).Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(History));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Q12RequiresExactlyTheIssuedRoomOrWholeProperty(bool whole)
    {
        var basis = VerifiedBasis(Expected, Line(Rent, 100));
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        var facts = Facts with { Origin = CommissionContractOrigin.LandlordNative };
        (Guid? RoomId, Guid? RentalPropertyId) direct = (null, Property);
        var target = whole ? direct : Target;
        var history = History with { Origin = CommissionContractOrigin.LandlordNative, Target = target };
        CommissionRecognitionResult Record(SimulatedCommissionIssue issue, (Guid?, Guid?) current) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, Expected, basis, issue, current, Paid);

        (Guid?, Guid?)[] invalid = [default, (Guid.Empty, null), (Target.RoomId, Property), (null, Guid.NewGuid())];
        foreach (var key in invalid)
            Assert.Equal(CommissionRecognitionStatus.Review, Record(history with { Target = key }, key).Status);

        Assert.Equal(CommissionRecognitionStatus.Review, Record(history, whole ? Target : direct).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(history, (Guid.NewGuid(), null)).Status);
        var first = Record(history, target);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(facts, first.Contribution!.Invoice);
        Assert.Equal(new ExactNumber(5, 1), first.Contribution.ExactFee);
        var moved = history with { Target = (Guid.NewGuid(), null) };
        Assert.Equal(CommissionRecognitionStatus.Review, Record(moved, moved.Target).Status);
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(history, target));
    }

    [Theory]
    [InlineData(nameof(Header.RentalContractId))]
    [InlineData(nameof(Header.IssuedByUserId))]
    [InlineData(nameof(Header.InvoiceNumber))]
    [InlineData(nameof(Header.CreatedAt))]
    public void Q12ReplacingTheEntireIssueSnapshotCannotReplay(string field)
    {
        var changed = field switch
        {
            nameof(Header.RentalContractId) => Expected with { RentalContractId = Guid.NewGuid() },
            nameof(Header.IssuedByUserId) => Expected with { IssuedByUserId = Guid.NewGuid() },
            nameof(Header.InvoiceNumber) => Expected with { InvoiceNumber = "HD2601ABCDEFGJ" },
            nameof(Header.CreatedAt) => Expected with { CreatedAt = Expected.CreatedAt.AddTicks(1) },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        var alternate = History with { Header = changed, RentTerms = Terms(changed, 100) };
        var rent = Line(Rent, 100);
        var service = Line(Service, 20);
        var payments = Collect(Published(120, 2));
        var ledger = new CommissionSimulator();
        CommissionRecognitionResult Record(Header header, params InvoiceItemRow[] items) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, header, VerifiedBasis(header, items),
                header == Expected ? History : alternate, Target, Paid);

        var first = Record(Expected, rent, service);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review), Record(changed, rent, service));
        var replay = Record(Expected, service, rent);
        Assert.Equal(CommissionRecognitionStatus.Replay, replay.Status);
        Assert.Same(first.Contribution, replay.Contribution);
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Equal(5, statement.AmountVnd);
        Assert.Same(first.Contribution, Assert.Single(statement.Lines).Source);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(changed, service, rent).Status);
        Assert.Same(first.Contribution, Record(Expected, rent, service).Contribution);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Q12CannotMixSourcesWithAndWithoutIssueIdentity(bool boundFirst)
    {
        var rent = Line(Rent, 100);
        var basis = VerifiedBasis(Expected, rent);
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        CommissionRecognitionResult Record(bool bound) => bound
            ? SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected, basis, History, Target, Paid)
            : payments.RecognizeCommission(ledger, Facts, Paid,
                [new(rent.Id.ToString("D"), CommissionLineKind.Rent, new(100, 1))]);

        var first = Record(boundFirst);
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(!boundFirst).Status);
        Assert.Equal(first with { Status = CommissionRecognitionStatus.Replay }, Record(boundFirst));
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Same(first.Contribution, Assert.Single(statement.Lines).Source);
    }

    private static async Task<CommissionRecognitionResult[]> Race<T>(
        Func<T, CommissionRecognitionResult> record, T first, T other)
    {
        using var start = new Barrier(2);
        Task<CommissionRecognitionResult> Compete(T value) => Task.Factory.StartNew(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            return record(value);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        return await Task.WhenAll(Compete(first), Compete(other));
    }

    [Fact]
    public async Task Q12CompetingContractsKeepOnlyTheWinningIdentity()
    {
        var rent = Line(Rent, 100);
        var payments = Collect(Published(100, 1));
        var ledger = new CommissionSimulator();
        var other = Expected with { RentalContractId = Guid.NewGuid() };
        var alternate = History with { Header = other, RentTerms = Terms(other, 100) };
        CommissionRecognitionResult Record(Header header) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, header, VerifiedBasis(header, rent),
                header == Expected ? History : alternate, Target, Paid);

        var results = await Race(Record, Expected, other);
        var winner = Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Recorded);
        Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Review);
        var expectedWon = results[0] == winner;
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Same(winner.Contribution, Assert.Single(statement.Lines).Source);
        Assert.Equal(winner with { Status = CommissionRecognitionStatus.Replay }, Record(expectedWon ? Expected : other));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(expectedWon ? other : Expected).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Q12LineProofRejectsEquivalentPersonPriceSwapBeforeRecordingAndReplay(bool replay)
    {
        var rent = Line(Rent, 100);
        var service = Line(Service, 20) with
        {
            PeriodEnd = Month.AddDays(1),
            Details = new("0.064516129", InvoiceUnits.PersonMonth, "310.00", new(null, null))
        };
        var changed = service with { Details = service.Details with { Quantity = "0.0322580645", UnitPrice = "620.00" } };
        Assert.Equal(new ExactNumber(20, 1), service.ExactAmount());
        Assert.Equal(service.ExactAmount(), changed.ExactAmount());
        var issued = IssueSnapshot.Capture(Invoice, Revision, [rent, service]);
        var payments = Collect(Published(120, 2));
        var ledger = new CommissionSimulator();
        CommissionRecognitionResult Record(InvoiceItemRow row) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected,
                Verify(issued, PaidInvoice, Revision, [row, rent]), History, Target, Paid);

        if (replay)
            Assert.Equal(CommissionRecognitionStatus.Recorded, Record(service).Status);
        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review), Record(changed));
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        if (!replay)
        {
            Assert.Empty(statement.Lines);
            Assert.Equal(0, statement.AmountVnd);
            return;
        }

        var valid = Record(service);
        Assert.Equal(CommissionRecognitionStatus.Replay, valid.Status);
        Assert.Equal(5, statement.AmountVnd);
        Assert.Same(valid.Contribution, Assert.Single(statement.Lines).Source);
    }

    [Fact]
    public void Q12OnlyTheIssuedSetCanClaimTheSource()
    {
        var rent = Line(Rent, 2_500_000);
        var service = Line(Service, 500_000);
        InvoiceItemRow[] items = [rent, service];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var payments = Collect(Published(3_000_000, 2));
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(IssueSnapshot? snapshot, InvoiceItemRow[] rows) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected,
                Verify(snapshot, PaidInvoice, Revision, rows), History with { RentTerms = Terms(Expected, 2_500_000) },
                Target, Paid).Status;

        Assert.Equal(CommissionRecognitionStatus.Review, Record(null, items));
        Assert.Equal(CommissionRecognitionStatus.Review,
            Record(issued, [rent, service with { ItemType = Rent, ServiceTypeId = null }]));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(issued, [.. items, Line(Rent, 50), Line(Deduction, -50)]));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(issued, items));
    }

    [Theory]
    [InlineData(true, 2_500_000, 3_000_000, 125_000)]
    [InlineData(false, 4_000_000, 4_300_000, 200_000)]
    public void Pay02And14And15OnlyTheWinnerContributes(bool cashFirst, int price, int total, int fee)
    {
        var rent = Line(Rent, price);
        InvoiceItemRow[] items = [rent, Line(Service, 500_000)];
        if (!cashFirst)
            items = [.. items, Line(Deduction, -200_000)];

        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var published = Published(total, items.Length);
        var payments = new RentPaymentSimulator([published]);
        var ledger = new CommissionSimulator();
        CommissionRecognitionResult Record() => SimulatedInvoiceCommission.Recognize(payments, ledger, Facts,
            Expected, Verify(issued, PaidInvoice, Revision, items), History with { RentTerms = Terms(Expected, price) },
            Target, Paid);

        var qr = payments.RequestQr(published.Key, Invoice.BillToUserId, Issued);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, qr.Status);
        Assert.Equal(qr.Instruction, payments.RequestQr(published.Key, Invoice.BillToUserId, Issued).Instruction);
        Assert.Equal(CommissionRecognitionStatus.Review, Record().Status);
        var bank = new SimulatedTransferObservation("sim_event", published.Key,
            new("sim_tx", published.Destination!, total, "VND", SimulatedTransferDirection.Incoming, Paid), Paid, true);
        SimulatedPaymentResult Cash() => payments.ConfirmCash(new(Owner, true), new(Guid.NewGuid(), published.Key, total), Paid);
        var winner = cashFirst ? Cash() : payments.ObserveTransfer(bank);
        var loser = cashFirst ? payments.ObserveTransfer(bank) : Cash();
        Assert.True(winner.NewlyRecognized);
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, loser.Status);
        var result = Record();
        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        var source = result.Contribution!;
        Assert.Equal(winner.Receipt!.ProofId, source.Evidence.ProofId);
        Assert.Equal(cashFirst ? CommissionRentEvidenceKind.ConfirmedCash : CommissionRentEvidenceKind.VerifiedBankTransfer,
            source.Evidence.Kind);
        Assert.Equal(Facts, source.Invoice);
        Assert.Equal(new ExactNumber(price, 1), source.ExactRent);
        Assert.Equal(rent.Id.ToString("D"), Assert.Single(source.InvoiceLines, x => x.Kind == CommissionLineKind.Rent).Key);
        Assert.Single(source.InvoiceLines, x => x.Kind == CommissionLineKind.Service);
        if (!cashFirst)
            Assert.Single(source.InvoiceLines, x => x.Kind == CommissionLineKind.Deduction);
        var statement = ledger.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Equal(fee, statement.AmountVnd);
        Assert.Same(source, Assert.Single(statement.Lines).Source);
        Assert.Equal(result with { Status = CommissionRecognitionStatus.Replay }, Record());
    }

    [Fact]
    public void FractionalRentIsNeverReplacedByItsDisplayedShare()
    {
        var draft = new InvoiceDraftLine(Rent, null, "Rent", Month, Month.AddDays(1), InvoiceUnits.Month, null,
            new("rent", InvoiceLineKind.Rent, 309, new(1, 31), new(309, 31), 10));
        var rent = InvoiceItemRow.From(draft, Guid.NewGuid(), Invoice.Id, Invoice.Revision);
        InvoiceItemRow[] items = [rent, Line(Surcharge, 20)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, PaidInvoice, Revision, items);
        var result = SimulatedInvoiceCommission.Recognize(Collect(Published(30, 2)), new(), Facts, Expected,
            basis, History with { RentTerms = Terms(Expected, 309, 1) }, Target, Paid);
        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        Assert.Equal(new ExactNumber(309, 31), result.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(309, 620), result.Contribution.ExactFee);
        Assert.Single(result.Contribution.InvoiceLines, x => x.Kind == CommissionLineKind.Surcharge);
    }

    [Fact]
    public void RejectsMismatchedOrIneligibleFactsBeforeClaimingProof()
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, PaidInvoice, Revision, items);
        var published = Published(100, 1);
        var payments = Collect(published);
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Check(CommissionInvoice facts, Header expected, SimulatedCommissionIssue history) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, expected, basis, history, Target, Paid).Status;
        CommissionRecognitionStatus Record(CommissionInvoice facts, Header expected) => Check(facts, expected, History);

        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts, Expected with { RentalContractId = Guid.NewGuid() }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts, Expected with { IssuedAt = Issued.AddTicks(1) }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts, Expected with { Revision = 1 }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { InvoiceId = Guid.NewGuid() }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { Version = 1 }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { InvoiceMonth = Month.AddMonths(1) }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { DueDate = Expected.DueDate.AddDays(1) }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { IssuedAt = Issued.AddTicks(1) }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { LandlordId = Revision.IssuedByUserId }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Facts with { PropertyId = Guid.Empty }, Expected));
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Record(Facts with { State = CommissionInvoiceState.Unpaid }, Expected));
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Check(Facts with { Origin = CommissionContractOrigin.External },
            Expected, History with { Origin = CommissionContractOrigin.External }));
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Record(Facts with { IsEffective = false }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(Facts, Expected));
    }

    [Fact]
    public void PublishedPayerTotalAndCountMustAgree()
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, PaidInvoice, Revision, items);
        var published = Published(100, 1);
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(SimulatedRentInvoice rent) =>
            SimulatedInvoiceCommission.Recognize(Collect(rent), ledger, Facts, Expected, basis, History, Target, Paid).Status;

        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { BillToUserId = Guid.NewGuid() }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { ValidLineCount = 2 }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { FinalVnd = 101 }));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(published));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pay07BConflictOnlyPermitsReplayOfAnExistingSource(bool closeFirst)
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, PaidInvoice, Revision, items);
        var rent = Published(100, 1);
        var payments = new RentPaymentSimulator([rent]);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(rent.Key, Invoice.BillToUserId, Issued).Status);
        var bank = new SimulatedTransferObservation("sim_event", rent.Key,
            new("sim_tx", rent.Destination!, 100, "VND", SimulatedTransferDirection.Incoming, Paid), Paid, true);
        Assert.True(payments.ObserveTransfer(bank).NewlyRecognized);
        CommissionRecognitionResult Record(CommissionSimulator ledger) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected, basis, History, Target, Paid);

        var existing = new CommissionSimulator();
        var prior = Record(existing);
        Assert.Equal(CommissionRecognitionStatus.Recorded, prior.Status);
        if (closeFirst)
        {
            var statement = existing.Close(new(Owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
            Assert.Same(prior.Contribution, Assert.Single(statement.Lines).Source);
        }
        var changed = bank with { EventId = "sim_variant", Transfer = bank.Transfer with { Amount = 101 } };
        payments.ObserveTransfer(changed);
        Assert.Single(payments.FindConflicts(bank.Transfer.Key));
        var changedTime = Verify(issued, PaidInvoice with { PaidAt = Paid.AddTicks(1) }, Revision, items);
        Assert.Equal(CommissionRecognitionStatus.Review, SimulatedInvoiceCommission.Recognize(
            payments, existing, Facts, Expected, changedTime, History, Target, Paid).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(new()).Status);
        var other = Expected with { IssuedByUserId = Guid.NewGuid() };
        var alternate = History with { Header = other, RentTerms = Terms(other, 100) };
        var results = await Race(header => SimulatedInvoiceCommission.Recognize(
            payments, existing, Facts, header, VerifiedBasis(header, items),
                header == Expected ? History : alternate, Target, Paid), Expected, other);
        Assert.Equal(prior with { Status = CommissionRecognitionStatus.Replay }, results[0]);
        Assert.Equal(CommissionRecognitionStatus.Review, results[1].Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(new()).Status);
        Assert.Equal(prior with { Status = CommissionRecognitionStatus.Replay }, Record(existing));
    }
}
