using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

// Use nonlocking SELECTs in the supplied DbContext and transaction. Never reacquire writer locks.
// Cover pending receipts and unresolved disagreements by reported ID and by stored (connection,
// reference) across revisions, including X when a retry proposes Y. Throw on incomplete coverage.
// Writers lock transfer, references, then obligation IDs (even if absent) and existing rows.
// Replace pending evidence with classified evidence atomically, without a gap in coverage.
internal interface IPaymentIntakeBlocks
{
    Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token);
    Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token);
    Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token);
}

internal sealed partial class PaymentStore
{
    // Only the validated closed registration opts in. Direct construction is unspecified.
    private bool ExplicitlyClosed { get; init; }

    internal static PaymentStore WithClosedIntake(TroneeDbContext context) =>
        new(context) { ExplicitlyClosed = true };

    internal bool IsClosedFor(TroneeDbContext context) => ExplicitlyClosed && ReferenceEquals(db, context);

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
