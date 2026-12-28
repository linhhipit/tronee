using System.Globalization;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments;
using Tronee.Api.Features.Payments.Domain;
using static Tronee.Api.Features.Billing.Persistence.InvoiceBasis;

namespace Tronee.UnitTests.Payments;

public sealed class SimulatedInvoiceCommissionIdentityTests
{
    private static readonly DateOnly Month = new(2026, 1, 1);
    private static readonly DateTimeOffset Issued = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Paid = Issued.AddDays(1);
    private const int Total = 3_000_000;
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid property = Guid.NewGuid();
    private readonly Guid payer = Guid.NewGuid();
    private readonly CommissionSimulator ledger = new();

    private Header Issue(string number) => new(Guid.NewGuid(), number, Guid.NewGuid(), payer, Month,
        Issued.AddHours(-1), 2, owner, Issued, new(2026, 2, 7));

    private SimulatedCommissionIssue History(Header header, decimal monthlyRent) =>
        new(header, owner, property, CommissionContractOrigin.Marketplace, (null, property),
            SimulatedRentTerms.Capture(header, [new(payer, Month, Month.AddMonths(1), monthlyRent, 1, 7)]));

    private SimulatedRentInvoice Publish(Header header) =>
        new(new(header.InvoiceId, header.Revision), owner, SimulatedInvoiceStatus.Unpaid,
            Total, 2, header.IssuedAt, null, payer);

    private Guid Collect(RentPaymentSimulator payments, SimulatedRentInvoice invoice)
    {
        var result = payments.ConfirmCash(new(owner, true), new(Guid.NewGuid(), invoice.Key, Total), Paid);
        Assert.True(result.NewlyRecognized);
        return result.Receipt!.ProofId;
    }

    private static InvoiceBasis PaidBasis(Header header, int rent)
    {
        var unpaid = new InvoiceRow
        {
            Id = header.InvoiceId,
            InvoiceNumber = header.InvoiceNumber,
            RentalContractId = header.RentalContractId,
            BillToUserId = header.BillToUserId,
            BillingMonth = Month,
            CreatedAt = header.CreatedAt,
            Revision = header.Revision,
            IssuedAt = header.IssuedAt,
            DueDate = header.DueDate,
            Status = InvoiceStatus.Unpaid
        };
        var revision = new InvoiceRevisionRow
        {
            InvoiceId = unpaid.Id,
            Revision = unpaid.Revision,
            IssuedAt = unpaid.IssuedAt,
            IssuedByUserId = header.IssuedByUserId,
            DueDate = unpaid.DueDate
        };
        InvoiceItemRow Item(InvoiceItemType type, int amount) => new()
        {
            Id = Guid.NewGuid(),
            InvoiceId = unpaid.Id,
            Revision = unpaid.Revision,
            ItemType = type,
            ServiceTypeId = type == InvoiceItemType.Service ? Guid.NewGuid() : null,
            DescriptionSnapshot = type.ToString(),
            PeriodStart = Month,
            PeriodEnd = Month.AddMonths(1),
            Details = new("1", InvoiceUnits.Month, amount.ToString("0.00", CultureInfo.InvariantCulture), new(null, null)),
            Amount = amount
        };
        InvoiceItemRow[] items = [Item(InvoiceItemType.Rent, rent), Item(InvoiceItemType.Service, Total - rent)];
        var snapshot = IssueSnapshot.Capture(unpaid, revision, items);
        Assert.NotNull(snapshot);
        var paid = unpaid with { Status = InvoiceStatus.Paid, PaidAt = Paid };
        Assert.Null(IssueSnapshot.Capture(paid, revision, items));
        Assert.Null(Verify(null, paid, revision, items));
        var basis = Verify(snapshot, paid, revision, items);
        Assert.NotNull(basis);
        Assert.Equal(header, basis.Invoice);
        return basis;
    }

    private CommissionInvoice Facts(Header header) => new(header.InvoiceId, header.Revision, owner, property,
        Month, header.DueDate, header.IssuedAt, CommissionContractOrigin.Marketplace, CommissionInvoiceState.Paid, true);

    private CommissionContribution RecordOnce(RentPaymentSimulator payments, CommissionInvoice facts,
        InvoiceBasis basis, SimulatedCommissionIssue history, Guid proof, int rent, int fee)
    {
        CommissionRecognitionResult Record() =>
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, basis.Invoice, basis, history, (null, property), Paid);

        var first = Record();
        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        var source = first.Contribution!;
        Assert.Equal(facts, source.Invoice);
        Assert.Equal(proof, source.Evidence.ProofId);
        Assert.Equal(new ExactNumber(rent, 1), source.ExactRent);
        Assert.Equal(new ExactNumber(fee, 1), source.ExactFee);
        Assert.Equal(2, source.InvoiceLines.Length);
        foreach (var line in basis.Lines)
        {
            var kind = line.ItemType == InvoiceItemType.Rent ? CommissionLineKind.Rent : CommissionLineKind.Service;
            Assert.Contains(new CommissionInvoiceLine(line.Id.ToString("D"), kind, line.ExactAmount)
            {
                RentTerms = kind == CommissionLineKind.Rent ? (Month, Month.AddMonths(1), rent) : null
            }, source.InvoiceLines);
        }
        var replay = Record();
        Assert.Equal(CommissionRecognitionStatus.Replay, replay.Status);
        Assert.Same(source, replay.Contribution);
        return source;
    }

    [Fact]
    public void Q12TwoPaidInvoicesWithEqualTotalsCannotExchangeTheirLines()
    {
        var a = Issue("HD2601ABCDEFGH");
        var b = Issue("HD2601ABCDEFGJ");
        var historyA = History(a, 2_500_000);
        var historyB = History(b, 2_000_000);
        var first = Publish(a);
        var second = Publish(b);
        var payments = new RentPaymentSimulator([first, second]);
        var proofA = Collect(payments, first);
        var proofB = Collect(payments, second);
        Assert.NotEqual(proofA, proofB);
        var basisA = PaidBasis(a, 2_500_000);
        var basisB = PaidBasis(b, 2_000_000);
        var factsA = Facts(a);
        var factsB = Facts(b);

        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review),
            SimulatedInvoiceCommission.Recognize(payments, ledger, factsA, b, basisB, historyB, (null, property), Paid));
        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review),
            SimulatedInvoiceCommission.Recognize(payments, ledger, factsB, a, basisA, historyA, (null, property), Paid));

        var sourceA = RecordOnce(payments, factsA, basisA, historyA, proofA, 2_500_000, 125_000);
        var sourceB = RecordOnce(payments, factsB, basisB, historyB, proofB, 2_000_000, 100_000);
        var statement = ledger.Close(new(owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Equal(225_000, statement.AmountVnd);
        Assert.Equal(2, statement.Lines.Length);
        Assert.Contains(statement.Lines, line => ReferenceEquals(line.Source, sourceA) && line.DisplayFeeVnd == 125_000);
        Assert.Contains(statement.Lines, line => ReferenceEquals(line.Source, sourceB) && line.DisplayFeeVnd == 100_000);
    }

    [Theory]
    [InlineData(nameof(Header.Revision))]
    [InlineData(nameof(Header.IssuedAt))]
    public void Q12AnInternallyConsistentIssueMustMatchTheWinningPayment(string field)
    {
        var header = Issue("HD2601ABCDEFGH");
        var other = field == nameof(Header.Revision)
            ? header with { Revision = 1 }
            : header with { IssuedAt = Issued.AddTicks(-1) };
        var history = History(header, 2_500_000);
        var otherHistory = History(other, 2_500_000);
        var published = Publish(header);
        var payments = new RentPaymentSimulator([published]);
        var proof = Collect(payments, published);
        var facts = Facts(header);

        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review),
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, other, PaidBasis(other, 2_500_000),
                otherHistory, (null, property), Paid));
        Assert.Equal(new CommissionRecognitionResult(CommissionRecognitionStatus.Review),
            SimulatedInvoiceCommission.Recognize(payments, ledger, facts, header, null, history, (null, property), Paid));

        var source = RecordOnce(payments, facts, PaidBasis(header, 2_500_000), history, proof, 2_500_000, 125_000);
        var statement = ledger.Close(new(owner, Month.AddMonths(1)), Issued.AddMonths(1)).Statement!;
        Assert.Same(source, Assert.Single(statement.Lines).Source);
        Assert.Equal(125_000, statement.AmountVnd);
    }
}
