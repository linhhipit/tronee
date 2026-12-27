using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record RentalOffer(
    decimal MonthlyRent, int MinimumMonths, int? MaximumMonths, int PaymentDay,
    string? RulesText, DepositPolicy Deposit)
{
    public string? Rules => string.IsNullOrWhiteSpace(RulesText) ? null : RulesText;

    public decimal DepositAmount => Deposit switch
    {
        DepositPolicy.FixedAmount policy => policy.Amount,
        DepositPolicy.ByRentMonths { Months: > 0 } policy => MonthlyRent * policy.Months,
        _ => 0
    };
}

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
    Guid RentalRequestId, RentalTarget Target, Guid ApplicantUserId, RentalTerms Terms,
    Guid LandlordUserId, int? MaxOccupantsSnapshot)
{
    public Guid DepositId => RentalRequestId;

    // Use this projection for a committed Held obligation when adapting to T06's source.
    public static GenerateRentalContract? FromHeld(RentalRequest request, RentalDeposit deposit) =>
        request.Status == RentalRequestStatus.Accepted && deposit.Status == RentalDepositStatus.Held &&
        request.Id == deposit.RentalRequestId
            ? new(request.Id, request.Target, request.ApplicantUserId, request.Terms,
                request.LandlordUserId, request.MaxOccupantsSnapshot)
            : null;
}

internal enum DepositExceptionReason { AfterRelease, IncorrectAmount, OutsidePaymentWindow, DuplicatePayment }
internal sealed record DepositException(Guid RentalRequestId, Guid TransactionId, DepositExceptionReason Reason);

internal interface IRentalRepository
{
    // Immutable routing hint only. Reload protected data after acquiring both locks.
    Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the transaction scoped to the canonical target. The operation must acquire the shared
    /// target lock before request locks and business reads. Commit state, receipts and intents together.
    /// </summary>
    Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken);
}

internal interface IDepositDecisionLock
{
    Task<(RentalDeposit? Deposit, bool HasContract)> LockDepositAsync(Guid id, CancellationToken token);
}

// Only for a repository that cannot commit a payment acceptance. Never infer this
// capability from an empty snapshot, an absent provider or a failed evidence read.
internal interface IClosedDepositSweep : IDepositDecisionLock
{
    bool IsIntakeClosed { get; }
}

internal interface IRentalTransaction : IDepositReconciliation, IRentalTargetLock
{
    // Lock by request identity after the target lock, including a new ID before its first write.
    Task LockRequestAsync(Guid rentalRequestId, CancellationToken cancellationToken);
    // Only for authorized Pending acceptance, after the request lock and before sampling the decision time.
    Task LockDepositCreationAsync(Guid rentalRequestId, CancellationToken cancellationToken);
    // Use current account/workspace authorization from the current transaction.
    Task<bool> HasWorkspaceAccessAsync(Guid actorId, RentalWorkspace workspace, CancellationToken cancellationToken);

    // T06 authoritative unfinished-handover intervals, read with the shared lock. The request's own hold is excluded.
    Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken cancellationToken);

    // Persist a simulated T08 opening under the same guard, unique on RentalRequestId. No provider I/O.
    Task StageDepositPaymentOpeningOnceAsync(
        RentalDeposit deposit, decimal amount, CancellationToken cancellationToken);

    // Resolve SourceKey to a stable event GUID and stage with unique (event GUID, recipient account).
    // Share this transaction with T10 or stage a durable app intent for T10 to consume after commit.
    Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken cancellationToken);

    // Resolve the canonical target and current owner even when the listing cannot receive requests.
    Task<RentalListing?> GetListingAsync(
        Guid applicantId, RentalPeriod period, int occupants, CancellationToken cancellationToken);

    // Current holds and committed contracts.
    Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken cancellationToken);
    Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken);
    // Pending or Accepted requests of this applicant for the canonical target.
    Task<IReadOnlyList<RentalRequest>> GetOpenRequestsAsync(Guid applicantId, CancellationToken cancellationToken);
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

internal abstract record DepositReconciliation(Guid RentalRequestId);

// A positive local signal under the deposit lock while collection is disabled.
// It carries neither verified receipts nor a claim about the state at the deadline.
internal sealed record ClosedIntakePendingReview(Guid RentalRequestId) : DepositReconciliation(RentalRequestId);

internal sealed record DepositSnapshot(
    Guid RentalRequestId, Guid? AcceptedTransactionId,
    bool HasUnresolvedTransfer, bool WasUnresolvedAtPaymentDeadline,
    IReadOnlyList<ReconciledDepositTransaction> Transactions) : DepositReconciliation(RentalRequestId);

internal interface IDepositReconciliation
{
    // DepositSnapshot describes the evidence for this obligation. Receipts are verified inbound transfers
    // to the expected account and reference. The flag covers in-flight or indeterminate reconciliation.
    // WasUnresolvedAtPaymentDeadline comes from T08 evidence at the original deadline.
    // Serialize this snapshot and acceptance with T08 intake; no provider I/O in this transaction.
    // Include the accepted receipt in the same snapshot. Null means evidence is unavailable;
    // an empty list asserts that no verified receipts exist. Never translate read errors to empty.
    Task<DepositReconciliation?> ReadDepositReconciliationAsync(
        Guid rentalRequestId, CancellationToken cancellationToken);

    // Unique on both the rental obligation and the source transaction; false means already linked.
    Task<bool> TryAcceptTransactionAsync(
        Guid rentalRequestId, Guid transactionId, CancellationToken cancellationToken);

    // Idempotent per source transaction. T08/Admin own subsequent reconciliation and simulated payout.
    Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken cancellationToken);
}
