using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class PaymentMatchingTests
{
    private static readonly Guid Connection = Guid.NewGuid();
    private static readonly PaymentScope Invoice = new(Guid.NewGuid(), 2, null);
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2030-06-01T00:00:00Z");
    private static readonly Transfer Transfer = new(Connection, "external", "ref", Invoice, 100, "VND", TransferDirection.Incoming, Start);

    [Fact]
    public void OnlyExactIncomingTransferIsCandidate()
    {
        Assert.Equal(TransferReview.Candidate, Match(Transfer));
        foreach (var changed in new[]
        {
            Transfer with { ConnectionId = Guid.NewGuid() },
            Transfer with { ReferenceCode = "REF" },
            Transfer with { ReferenceCode = null },
            Transfer with { Scope = Invoice with { Revision = 1 } },
            Transfer with { Scope = Invoice with { InvoiceId = Guid.NewGuid() } },
            Transfer with { Scope = new(null, null, Invoice.InvoiceId) },
            Transfer with { Amount = 99 },
            Transfer with { Amount = 101 },
            Transfer with { Currency = "USD" },
            Transfer with { Direction = TransferDirection.Outgoing },
            Transfer with { OccurredAt = Start.AddSeconds(-1) }
        })
            Assert.Equal(TransferReview.Mismatch, Match(changed));
    }

    [Fact]
    public void DepositIncludesDeadlineAndKeepsOriginalAmount()
    {
        var deposit = new PaymentScope(null, null, Guid.NewGuid());
        var deadline = Start.AddHours(24);
        var payment = Transfer with { Scope = deposit, OccurredAt = deadline };
        Assert.Equal(TransferReview.Candidate, Review(payment));
        Assert.Equal(TransferReview.Mismatch, Review(payment with { OccurredAt = deadline.AddTicks(10) }));
        Assert.Equal(TransferReview.Mismatch, Review(payment with { Amount = 101 }));
        Assert.Equal(TransferReview.Mismatch, Review(payment with { Scope = Invoice }));

        TransferReview Review(Transfer observed) => observed.Assess(Connection, "ref", deposit, 100, Start, deadline);
    }

    [Fact]
    public void AmbiguousOrMissingObligationsCannotMatchEvenWhenIdentical()
    {
        PaymentScope[] invalid =
        [
            new(null, null, null), new(Guid.Empty, 1, null), new(null, null, Guid.Empty),
            Invoice with { Revision = null }, Invoice with { Revision = 0 },
            Invoice with { RentalDepositId = Guid.NewGuid() }, new(null, 1, Guid.NewGuid())
        ];
        foreach (var scope in invalid)
        {
            var payment = Transfer with { Scope = scope };
            Assert.Equal(TransferReview.Mismatch, payment.Assess(Connection, "ref", scope, 100, Start, null));
        }
    }

    private static TransferReview Match(Transfer transfer) =>
        transfer.Assess(Connection, "ref", Invoice, 100, Start, null);
}
