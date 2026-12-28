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
    private static readonly Header Expected = new(Invoice.Id, Invoice.InvoiceNumber, Invoice.RentalContractId,
        Invoice.BillToUserId, Month, Invoice.CreatedAt, 2, Revision.IssuedByUserId, Issued, new(2026, 2, 7));
    private static readonly CommissionInvoice Facts = new(Invoice.Id, 2, Owner, Guid.NewGuid(), Month,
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
                Verify(snapshot, Invoice, Revision, rows), Paid).Status;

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
            Expected, Verify(issued, Invoice, Revision, items), Paid);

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
        var basis = Verify(issued, Invoice, Revision, items);
        var result = SimulatedInvoiceCommission.Recognize(Collect(Published(30, 2)), new(), Facts, Expected, basis, Paid);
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
        var basis = Verify(issued, Invoice, Revision, items);
        var published = Published(100, 1);
        var payments = Collect(published);
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(CommissionInvoice facts, Header expected) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, expected, basis, Paid).Status;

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
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Record(Facts with { Origin = CommissionContractOrigin.External }, Expected));
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Record(Facts with { IsEffective = false }, Expected));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(Facts, Expected));
    }

    [Fact]
    public void PublishedPayerTotalAndCountMustAgree()
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, Invoice, Revision, items);
        var published = Published(100, 1);
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(SimulatedRentInvoice rent) =>
            SimulatedInvoiceCommission.Recognize(Collect(rent), ledger, Facts, Expected, basis, Paid).Status;

        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { BillToUserId = Guid.NewGuid() }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { ValidLineCount = 2 }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(published with { FinalVnd = 101 }));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(published));
    }

    [Fact]
    public void Pay07BConflictOnlyPermitsReplayOfAnExistingSource()
    {
        InvoiceItemRow[] items = [Line(Rent, 100)];
        var issued = IssueSnapshot.Capture(Invoice, Revision, items);
        var basis = Verify(issued, Invoice, Revision, items);
        var rent = Published(100, 1);
        var payments = new RentPaymentSimulator([rent]);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(rent.Key, Invoice.BillToUserId, Issued).Status);
        var bank = new SimulatedTransferObservation("sim_event", rent.Key,
            new("sim_tx", rent.Destination!, 100, "VND", SimulatedTransferDirection.Incoming, Paid), Paid, true);
        Assert.True(payments.ObserveTransfer(bank).NewlyRecognized);
        CommissionRecognitionResult Record(CommissionSimulator ledger) =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, Facts, Expected, basis, Paid);

        var existing = new CommissionSimulator();
        var prior = Record(existing);
        Assert.Equal(CommissionRecognitionStatus.Recorded, prior.Status);
        var changed = bank with { EventId = "sim_variant", Transfer = bank.Transfer with { Amount = 101 } };
        payments.ObserveTransfer(changed);
        Assert.Single(payments.FindConflicts(bank.Transfer.Key));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(new()).Status);
        Assert.Equal(prior with { Status = CommissionRecognitionStatus.Replay }, Record(existing));
    }
}
