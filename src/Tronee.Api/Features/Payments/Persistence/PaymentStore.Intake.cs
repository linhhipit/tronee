using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

// Read pending receipts and unresolved source disagreements in the supplied transaction.
// Include both reported and reference-linked obligations across revisions. Throw on incomplete
// coverage. Writers must lock references then obligation rows and classify atomically.
internal interface IPaymentIntakeBlocks
{
    Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token);
    Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token);
    Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token);
}

internal sealed partial class PaymentStore
{
    // The public constructor remains for the release without an intake channel.
    private readonly IPaymentIntakeBlocks? intake;

    internal PaymentStore(TroneeDbContext db, IPaymentIntakeBlocks intake) : this(db)
    {
        this.intake = intake ?? throw new ArgumentNullException(nameof(intake));
    }

    private IPaymentIntakeBlocks CheckedIntake()
    {
        if (intake is IScopedPaymentIntakeBlocks scoped && !ReferenceEquals(scoped.Context, db))
            throw new InvalidOperationException("IPaymentIntakeBlocks must be bound to the current TroneeDbContext.");

        return intake ?? throw new InvalidOperationException("Payment intake is closed.");
    }

    private async Task<bool> BlocksDepositAsync(Guid id, CancellationToken token) =>
        intake is not null && (await CheckedIntake().FindDepositsAsync(db, [id], token)).Contains(id);
}
