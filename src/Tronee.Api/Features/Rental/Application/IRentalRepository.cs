using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record RentalOffer(
    decimal MonthlyRent, int MinimumMonths, int? MaximumMonths, int PaymentDay,
    string? RulesText, DepositPolicy Deposit);

internal abstract record DepositPolicy
{
    private DepositPolicy() { }

    internal sealed record ByRentMonths(int Months) : DepositPolicy;
    internal sealed record FixedAmount(decimal Amount) : DepositPolicy;
}

internal sealed record RentalListing(
    Guid OwnerUserId, bool CanReceiveRentalRequests, bool HasRequiredContractData, RentalOffer? Offer, int? MaxOccupants);

internal enum SigningResolution { Pending, Finalizing, NeedsReview, Finalized, ExpiredConfirmed }

internal sealed record GenerateRentalContract(
    Guid RentalRequestId, RentalTarget Target, Guid ApplicantUserId, RentalTerms Terms);

internal enum DepositExceptionReason { AfterRelease, IncorrectAmount, OutsidePaymentWindow, DuplicatePayment }
internal sealed record DepositException(Guid RentalRequestId, Guid TransactionId, DepositExceptionReason Reason);

internal interface IRentalRepository
{
    Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken);

    /// <summary>
    /// Serializes writes per canonical target, also when no rental row exists yet. All rental writers and
    /// the T06 availability/handover writers share this guard. Recheck availability inside the transaction.
    /// Commit state, accepted receipt and intents together, or roll back all of them on failure.
    /// </summary>
    Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken);
}

internal interface IRentalTransaction : IDepositReconciliation
{
    // Resolve the canonical target and current owner even when the listing cannot receive requests.
    Task<RentalListing?> GetListingAsync(
        Guid applicantId, RentalPeriod period, int occupants, CancellationToken cancellationToken);

    // Current holds, committed contracts and any interval blocked by unfinished physical handover.
    Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken cancellationToken);
    Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<RentalRequest>> GetPendingRequestsAsync(CancellationToken cancellationToken);
    Task SaveRequestAsync(RentalRequest request, CancellationToken cancellationToken);
    Task<RentalDeposit?> GetDepositAsync(Guid rentalRequestId, CancellationToken cancellationToken);
    Task SaveDepositAsync(RentalDeposit deposit, CancellationToken cancellationToken);

    // T06 owns proof, signing expiry and settlement. Finalized and ExpiredConfirmed are terminal.
    Task<SigningResolution> GetSigningResolutionAsync(Guid rentalRequestId, CancellationToken cancellationToken);

    // Unique by RentalRequestId. T06 consumes after commit and chooses the then-current template.
    Task EnqueueContractOnceAsync(GenerateRentalContract intent, CancellationToken cancellationToken);
}

internal sealed record ReconciledDepositTransaction(
    Guid Id, Guid RentalRequestId, decimal Amount, DateTimeOffset ReceivedAt, DateTimeOffset ReconciledAt);

internal sealed record DepositReconciliation(
    bool HasUnresolvedTransfer, bool WasUnresolvedAtPaymentDeadline,
    IReadOnlyList<ReconciledDepositTransaction> Transactions);

internal interface IDepositReconciliation
{
    // T08's local, authoritative intake for this obligation. Receipts are verified inbound transfers
    // to the expected account and reference. The flag covers in-flight or indeterminate reconciliation.
    // WasUnresolvedAtPaymentDeadline comes from T08 evidence at the original deadline.
    // Serialize this snapshot and acceptance with T08 intake; no provider I/O in this transaction.
    Task<DepositReconciliation> ReadDepositReconciliationAsync(
        Guid rentalRequestId, CancellationToken cancellationToken);

    Task<Guid?> GetAcceptedTransactionAsync(Guid rentalRequestId, CancellationToken cancellationToken);

    // Unique on both the rental obligation and the source transaction; false means already linked.
    Task<bool> TryAcceptTransactionAsync(
        Guid rentalRequestId, Guid transactionId, CancellationToken cancellationToken);

    // Idempotent per source transaction. T08/Admin own subsequent reconciliation and simulated payout.
    Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken cancellationToken);
}
