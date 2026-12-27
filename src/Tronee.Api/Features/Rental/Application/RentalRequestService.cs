using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record RentalActor(Guid UserId, bool HasValidKyc);

// Terms are the ones the applicant saw. They are compared with the current offer and never stored as sent.
internal sealed record SubmitRentalRequest(RentalTarget Target, RentalTerms Terms);

internal enum RentalOutcome
{
    Submitted, Accepted, Rejected, Cancelled, Expired, AwaitingPayment, VerifyingPayment, Held, SigningFinalized,
    ResourceUnavailable, InvalidTerms, TermsChanged, Unavailable, MissingContractData, InvalidState, WithdrawalBlocked,
    TransactionNotReconciled, ReconciliationUnavailable
}

internal sealed record RentalResult(RentalOutcome Outcome, Guid? RentalRequestId = null);

internal sealed class RentalRequestService(IRentalRepository repository, TimeProvider clock)
{
    public Task<RentalResult> SubmitAsync(RentalActor actor, SubmitRentalRequest input, CancellationToken token = default)
    {
        if (actor.UserId == Guid.Empty || !actor.HasValidKyc)
            return Task.FromResult(new RentalResult(RentalOutcome.ResourceUnavailable));

        return repository.ForTargetAsync(input.Target, async tx =>
        {
            await tx.AcquireTargetAsync(input.Target, token);
            var now = clock.GetUtcNow();
            if (!await tx.HasWorkspaceAccessAsync(actor.UserId, RentalWorkspace.Tenant, token))
                return new RentalResult(RentalOutcome.ResourceUnavailable);

            // A repeated send returns the open request, even after the landlord accepted it or changed the offer.
            var open = await tx.GetOpenRequestsAsync(actor.UserId, token);
            if (open.FirstOrDefault(sent => sent.Terms == input.Terms) is { } existing)
                return new RentalResult(RentalOutcome.Submitted, existing.Id);

            var listing = await tx.GetListingAsync(actor.UserId, input.Terms.Period, input.Terms.Occupants, token);
            if (listing is null)
                return new RentalResult(RentalOutcome.ResourceUnavailable);
            if (!listing.CanReceiveRentalRequests)
                return new RentalResult(RentalOutcome.Unavailable);
            if (listing.OwnerUserId == actor.UserId)
                return new RentalResult(RentalOutcome.ResourceUnavailable);

            var terms = Snapshot(input.Terms.Period, input.Terms.Occupants, listing.Offer, listing.MaxOccupants, VietnamCalendar.Today(now));
            if (terms is null)
                return new RentalResult(RentalOutcome.InvalidTerms);
            if (terms != input.Terms)
                return new RentalResult(RentalOutcome.TermsChanged);
            if (await IsUnavailableAsync(tx, terms.Period, token))
                return new RentalResult(RentalOutcome.Unavailable);

            var request = new RentalRequest(Guid.NewGuid(), input.Target, actor.UserId, listing.OwnerUserId,
                terms, listing.MaxOccupants, now);
            await tx.LockRequestAsync(request.Id, token);
            await tx.SaveRequestAsync(request, token);
            await StageNoticeAsync(tx, request, RentalNotificationEvent.Requested, now, token);
            return new RentalResult(RentalOutcome.Submitted, request.Id);
        }, token);
    }

    public Task<RentalResult> AcceptAsync(Guid id, Guid landlordId, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            var listing = await GetListingAsync(tx, request, token);
            if (!await CanActAsLandlordAsync(tx, request, listing, landlordId, token))
                return RentalOutcome.ResourceUnavailable;
            if (request.Status == RentalRequestStatus.Accepted)
                return RentalOutcome.Accepted;
            if (request.Status == RentalRequestStatus.Expired)
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Pending)
                return RentalOutcome.InvalidState;

            await tx.LockDepositCreationAsync(id, token);
            now = clock.GetUtcNow();
            if (await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;
            if (listing is null || !listing.CanReceiveRentalRequests || request.Terms.Occupants > listing.MaxOccupants ||
                await IsUnavailableAsync(tx, request.Terms.Period, token))
                return RentalOutcome.Unavailable;
            if (!listing.HasRequiredContractData)
                return RentalOutcome.MissingContractData;

            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Accepted, now), token);
            var deposit = RentalDeposit.Open(id, now);
            await tx.SaveDepositAsync(deposit, token);
            await StageNoticeAsync(tx, request, RentalNotificationEvent.Accepted, now, token);
            await StageNoticeAsync(tx, request, RentalNotificationEvent.DepositDue, now, token, deposit.PaymentDeadlineAt);
            return RentalOutcome.Accepted;
        }, token);

    public Task<RentalResult> RejectAsync(Guid id, Guid landlordId, string reason, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            var listing = await GetListingAsync(tx, request, token);
            if (!await CanActAsLandlordAsync(tx, request, listing, landlordId, token))
                return RentalOutcome.ResourceUnavailable;
            if (request.Status == RentalRequestStatus.Rejected)
                return RentalOutcome.Rejected;
            if (request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Pending || string.IsNullOrWhiteSpace(reason))
                return RentalOutcome.InvalidState;

            await RejectRequestAsync(tx, request, now, reason.Trim(), token);
            return RentalOutcome.Rejected;
        }, token);

    public Task<RentalResult> WithdrawAsync(Guid id, Guid applicantId, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            if (!await CanActAsTenantAsync(tx, request, applicantId, token))
                return RentalOutcome.ResourceUnavailable;
            if (request.Status == RentalRequestStatus.Cancelled)
                return RentalOutcome.Cancelled;
            if (request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;

            if (request.Status == RentalRequestStatus.Accepted)
            {
                var decision = await GetDepositDecisionAsync(tx, request, token);
                if (decision is null || tx is IDepositDecisionLock && !await CanActAsTenantAsync(tx, request, applicantId, token))
                    return RentalOutcome.ResourceUnavailable;
                var deposit = decision.Deposit;
                if (deposit?.Status != RentalDepositStatus.PendingPayment)
                    return RentalOutcome.WithdrawalBlocked;
                // The deposit lock can delay a withdrawal past either deadline.
                var read = await ReadEvidenceAsync(tx, request, deposit, token);
                if (decision.Blocked)
                    return RentalOutcome.WithdrawalBlocked;
                now = clock.GetUtcNow();
                read = ValidateEvidence(request, deposit, read, now);
                if (now >= deposit.PaymentDeadlineAt)
                {
                    var resolution = await ApplyEvidenceAsync(tx, request, deposit, read, null, now, token);
                    return resolution == RentalOutcome.Expired ? resolution : RentalOutcome.WithdrawalBlocked;
                }

                if (read is not DepositSnapshot evidence || evidence.HasUnresolvedTransfer || evidence.Transactions.Any(receipt =>
                    IsEligible(receipt, request, deposit, evidence.WasUnresolvedAtPaymentDeadline)))
                    return RentalOutcome.WithdrawalBlocked;

                await tx.SaveDepositAsync(deposit.Transition(RentalDepositStatus.Cancelled, now), token);
            }
            else if (request.Status != RentalRequestStatus.Pending)
            {
                return RentalOutcome.InvalidState;
            }

            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Cancelled, now), token);
            // Only an accepted request held the period, so only then does the landlord need to know it is free again.
            if (request.Status == RentalRequestStatus.Accepted)
                await StageNoticeAsync(tx, request, RentalNotificationEvent.Withdrawn, now, token);
            return RentalOutcome.Cancelled;
        }, token);

    public Task<RentalResult> OpenDepositPaymentAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            async Task<bool> CanOpenAsync() =>
                await CanAccessAsync(tx, request, actorId, RentalWorkspace.Tenant, token) ||
                await CanAccessAsync(tx, request, actorId, RentalWorkspace.Landlord, token);

            if (!await CanOpenAsync())
                return RentalOutcome.ResourceUnavailable;
            if (request.Status == RentalRequestStatus.Expired)
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Accepted)
                return RentalOutcome.InvalidState;

            var decision = await GetDepositDecisionAsync(tx, request, token);
            if (decision is null || tx is IDepositDecisionLock && !await CanOpenAsync())
                return RentalOutcome.ResourceUnavailable;
            var deposit = decision.Deposit;
            if (deposit is null)
                return RentalOutcome.InvalidState;
            if (deposit.Status != RentalDepositStatus.PendingPayment)
                return deposit.Status == RentalDepositStatus.Held ? RentalOutcome.Held : RentalOutcome.InvalidState;
            if (await tx.HasHandoverConflictAsync(request.Terms.Period, token))
                return RentalOutcome.Unavailable;

            var outcome = await ReconcileAsync(tx, request, deposit, null, now, decision.Blocked, token);
            if (outcome != RentalOutcome.AwaitingPayment)
                return outcome;

            var listing = await GetListingAsync(tx, request, token);
            if (listing?.HasRequiredContractData != true)
                return RentalOutcome.MissingContractData;

            await tx.StageDepositPaymentOpeningOnceAsync(deposit, request.Terms.DepositAmount, token);
            return RentalOutcome.AwaitingPayment;
        }, token);

    // T10 must recheck an old notification against the current record and requested workspace.
    public Task<bool> CanOpenNotificationTargetAsync(Guid id, Guid actorId, RentalWorkspace workspace,
        CancellationToken token = default) =>
        WithLockedRequestAsync(id, (tx, request) => CanAccessAsync(tx, request, actorId, workspace, token), false, token);

    public Task<RentalResult> ReconcileDepositAsync(Guid id, CancellationToken token = default) =>
        ReconcileAsync(id, null, token);

    internal Task<RentalResult> SweepDepositAsync(Guid id, CancellationToken token) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            if (repository is not PostgresRentalRepository || tx is not IClosedDepositSweep { IsIntakeClosed: true } sweep)
                return await ReconcileCurrentAsync(tx, request, null, now, token);

            var (deposit, hasContract) = await sweep.LockDepositAsync(id, token);
            var latest = await tx.GetRequestAsync(id, token);
            now = clock.GetUtcNow();
            if (hasContract || latest is null || latest.Id != id || latest.Target != request.Target || id == Guid.Empty ||
                latest.Status != RentalRequestStatus.Accepted || !IsValidMoney(latest.Terms.DepositAmount) ||
                deposit is null || deposit.RentalRequestId != id || deposit.Status != RentalDepositStatus.PendingPayment ||
                deposit.CreatedAt == default || deposit.PaymentDeadlineAt - deposit.CreatedAt != TimeSpan.FromHours(24) ||
                deposit.UpdatedAt < deposit.CreatedAt || deposit.UpdatedAt > now)
                return RentalOutcome.ReconciliationUnavailable;

            if (!deposit.HasReconciliationWindowEnded(now))
                return await ReconcileAsync(tx, latest, deposit, null, now, false, token);

            // A committed acceptance requires Held or Settled. Bank observations cannot
            // change this locked PendingPayment into an acceptance in closed mode.
            await ExpireDepositAsync(tx, latest, deposit, now, token);
            return RentalOutcome.Expired;
        }, token);

    // T08 calls after its reconciled evidence is available to the transaction.
    public Task<RentalResult> ApplyReconciledTransactionAsync(Guid id, Guid transactionId, CancellationToken token = default) =>
        ReconcileAsync(id, transactionId, token);

    private Task<RentalResult> ReconcileAsync(Guid id, Guid? transactionId, CancellationToken token) =>
        OnRequestAsync(id, (tx, request, now) => ReconcileCurrentAsync(tx, request, transactionId, now, token), token);

    private sealed record DepositDecision(RentalDeposit? Deposit, bool Blocked);

    private async Task<DepositDecision?> GetDepositDecisionAsync(
        IRentalTransaction tx, RentalRequest request, CancellationToken token)
    {
        var initial = await tx.GetDepositAsync(request.Id, token);
        if (request.Status != RentalRequestStatus.Accepted || tx is not IDepositDecisionLock locks)
            return new(initial, false);

        var (deposit, hasContract) = await locks.LockDepositAsync(request.Id, token);
        // Never follow a changed target or act on an applicant authorized before the wait.
        if (await tx.GetRequestAsync(request.Id, token) != request)
            return null;

        // A contract is expected for paid deposits. Preserve receipt and exception processing there.
        var blocked = deposit is { Status: RentalDepositStatus.PendingPayment } &&
            (hasContract || deposit.RentalRequestId != request.Id || initial != deposit ||
             deposit.CreatedAt == default || deposit.PaymentDeadlineAt - deposit.CreatedAt != TimeSpan.FromHours(24) ||
             deposit.UpdatedAt < deposit.CreatedAt || deposit.UpdatedAt > clock.GetUtcNow());
        return new(deposit, blocked);
    }

    private async Task<RentalOutcome> ReconcileCurrentAsync(
        IRentalTransaction tx, RentalRequest request, Guid? transactionId, DateTimeOffset now, CancellationToken token)
    {
        var decision = await GetDepositDecisionAsync(tx, request, token);
        if (decision is null)
            return RentalOutcome.ReconciliationUnavailable;
        return decision.Deposit is null ? RentalOutcome.InvalidState :
            await ReconcileAsync(tx, request, decision.Deposit, transactionId, now, decision.Blocked, token);
    }

    private async Task<RentalOutcome> ReconcileAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, Guid? transactionId,
        DateTimeOffset now, bool blocked, CancellationToken token)
    {
        var read = await ReadEvidenceAsync(tx, request, deposit, token);
        if (blocked)
            return RentalOutcome.ReconciliationUnavailable;
        // Even a clean read can have waited across either deadline.
        if (read is ClosedIntakePendingReview || tx is IDepositDecisionLock && request.Status == RentalRequestStatus.Accepted)
            now = clock.GetUtcNow();
        return await ApplyEvidenceAsync(tx, request, deposit, ValidateEvidence(request, deposit, read, now), transactionId, now, token);
    }

    private static async Task<RentalOutcome> ApplyEvidenceAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, DepositReconciliation? read,
        Guid? transactionId, DateTimeOffset now, CancellationToken token)
    {
        var id = request.Id;
        if (read is ClosedIntakePendingReview)
        {
            if (transactionId is not null)
                return RentalOutcome.ReconciliationUnavailable;
            if (request.Status == RentalRequestStatus.Expired && deposit.Status == RentalDepositStatus.Expired)
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Accepted || deposit.Status != RentalDepositStatus.PendingPayment ||
                deposit.CreatedAt == default || deposit.PaymentDeadlineAt - deposit.CreatedAt != TimeSpan.FromHours(24) ||
                deposit.UpdatedAt < deposit.CreatedAt || deposit.UpdatedAt > now || !deposit.HasReconciliationWindowEnded(now))
                return RentalOutcome.ReconciliationUnavailable;

            await ExpireDepositAsync(tx, request, deposit, now, token);
            return RentalOutcome.Expired;
        }
        if (read is not DepositSnapshot reconciliation)
            return RentalOutcome.ReconciliationUnavailable;

        var receipts = reconciliation.Transactions;
        if (transactionId is Guid transaction && !receipts.Any(receipt => receipt.Id == transaction))
            return RentalOutcome.TransactionNotReconciled;

        var accepted = reconciliation.AcceptedTransactionId;
        foreach (var receipt in receipts)
        {
            if (receipt.Id == accepted)
                continue;

            if (request.Status is RentalRequestStatus.Expired or RentalRequestStatus.Cancelled)
            {
                await RecordExceptionAsync(DepositExceptionReason.AfterRelease);
                continue;
            }
            if (accepted is not null || deposit.Status == RentalDepositStatus.Held)
            {
                await RecordExceptionAsync(DepositExceptionReason.DuplicatePayment);
                continue;
            }
            if (request.Status != RentalRequestStatus.Accepted || deposit.Status != RentalDepositStatus.PendingPayment)
                continue;
            if (receipt.Amount != request.Terms.DepositAmount)
            {
                await RecordExceptionAsync(DepositExceptionReason.IncorrectAmount);
                continue;
            }
            if (!IsInPaymentWindow(receipt, deposit))
            {
                await RecordExceptionAsync(DepositExceptionReason.OutsidePaymentWindow);
                continue;
            }
            if (!IsWithinReconciliationWindow(receipt, deposit, reconciliation.WasUnresolvedAtPaymentDeadline))
            {
                await RecordExceptionAsync(DepositExceptionReason.AfterRelease);
                continue;
            }
            if (!await tx.TryAcceptTransactionAsync(id, receipt.Id, token))
            {
                await RecordExceptionAsync(DepositExceptionReason.DuplicatePayment);
                continue;
            }

            accepted = receipt.Id;
            deposit = deposit.Transition(RentalDepositStatus.Held, now);
            await tx.SaveDepositAsync(deposit, token);
            var intent = GenerateRentalContract.FromHeld(request, deposit)
                ?? throw new InvalidOperationException("The held deposit must belong to the accepted request.");
            await tx.EnqueueContractOnceAsync(intent, token);
            await StageNoticeAsync(tx, request, RentalNotificationEvent.DepositHeld, now, token);

            async Task RecordExceptionAsync(DepositExceptionReason reason)
            {
                await tx.RecordDepositExceptionOnceAsync(new(id, receipt.Id, reason), token);
                await StageNoticeAsync(tx, request, RentalNotificationEvent.DepositException, now, token, transactionId: receipt.Id);
            }
        }

        if (request.Status == RentalRequestStatus.Expired)
            return RentalOutcome.Expired;
        if (request.Status == RentalRequestStatus.Cancelled)
            return RentalOutcome.Cancelled;
        if (deposit.Status == RentalDepositStatus.Held)
            return RentalOutcome.Held;
        if (request.Status != RentalRequestStatus.Accepted || deposit.Status != RentalDepositStatus.PendingPayment)
            return RentalOutcome.InvalidState;
        if (deposit.HasReconciliationWindowEnded(now) || (now >= deposit.PaymentDeadlineAt &&
            (!reconciliation.HasUnresolvedTransfer || !reconciliation.WasUnresolvedAtPaymentDeadline)))
        {
            await ExpireDepositAsync(tx, request, deposit, now, token);
            return RentalOutcome.Expired;
        }

        if (!reconciliation.HasUnresolvedTransfer)
            return RentalOutcome.AwaitingPayment;

        await StageNoticeAsync(tx, request, RentalNotificationEvent.DepositVerifying, now, token);
        return RentalOutcome.VerifyingPayment;
    }

    public Task<RentalResult> ExpirePendingAsync(Guid id, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
            request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token)
                ? RentalOutcome.Expired
                : RentalOutcome.InvalidState, token);

    public Task<RentalResult> ApplySigningResolutionAsync(Guid id, CancellationToken token = default) =>
        OnRequestAsync(id, (tx, request, now) => ApplySigningResolutionAsync(tx, request, now, token), token);

    // T06 calls inside its signing transaction after taking the target and request locks and
    // staging the new authoritative resolution. The transaction stays open through both writes.
    public async Task<RentalOutcome> ApplyLockedSigningResolutionAsync(IRentalTransaction tx, RentalTarget target,
        Guid id, CancellationToken token = default)
    {
        var request = await tx.GetRequestAsync(id, token);
        return request is null || request.Target != target
            ? RentalOutcome.ResourceUnavailable
            : await ApplySigningResolutionAsync(tx, request, clock.GetUtcNow(), token);
    }

    private static async Task<RentalOutcome> ApplySigningResolutionAsync(
        IRentalTransaction tx, RentalRequest request, DateTimeOffset now, CancellationToken token)
    {
        if (request.Status == RentalRequestStatus.Expired)
            return RentalOutcome.Expired;
        var deposit = await tx.GetDepositAsync(request.Id, token);
        if (request.Status != RentalRequestStatus.Accepted ||
            deposit?.Status is not (RentalDepositStatus.Held or RentalDepositStatus.Settled))
            return RentalOutcome.InvalidState;

        var resolution = await tx.GetSigningResolutionAsync(request.Id, token);
        if (resolution == SigningResolution.ExpiredConfirmed)
        {
            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
            return RentalOutcome.Expired;
        }
        if (resolution != SigningResolution.Finalized)
            return RentalOutcome.Held;

        var pending = await tx.GetPendingRequestsAsync(token);
        foreach (var candidate in pending.Where(r => r.Target == request.Target &&
                     r.Terms.Period.Overlaps(request.Terms.Period)).OrderBy(r => r.Id))
        {
            await tx.LockRequestAsync(candidate.Id, token);
            var competitor = await tx.GetRequestAsync(candidate.Id, token);
            if (competitor is not { Status: RentalRequestStatus.Pending } || competitor.Target != request.Target ||
                !competitor.Terms.Period.Overlaps(request.Terms.Period))
                continue;
            if (!await ExpireIfPastStartAsync(tx, competitor, now, token))
                await RejectRequestAsync(tx, competitor, now, "Khoảng thuê không còn khả dụng.", token);
        }
        return RentalOutcome.SigningFinalized;
    }

    private Task<RentalResult> OnRequestAsync(
        Guid id, Func<IRentalTransaction, RentalRequest, DateTimeOffset, Task<RentalOutcome>> operation, CancellationToken token) =>
        WithLockedRequestAsync(id, async (tx, request) =>
        {
            var outcome = await operation(tx, request, clock.GetUtcNow());
            return new RentalResult(outcome, outcome == RentalOutcome.ResourceUnavailable ? null : id);
        }, new(RentalOutcome.ResourceUnavailable), token);

    private async Task<TResult> WithLockedRequestAsync<TResult>(Guid id,
        Func<IRentalTransaction, RentalRequest, Task<TResult>> operation, TResult unavailable, CancellationToken token)
    {
        var target = await repository.FindTargetAsync(id, token);
        if (target is null)
            return unavailable;

        return await repository.ForTargetAsync(target, async tx =>
        {
            await tx.AcquireTargetAsync(target, token);
            await tx.LockRequestAsync(id, token);
            var request = await tx.GetRequestAsync(id, token);
            return request is null || request.Id != id || request.Target != target ? unavailable : await operation(tx, request);
        }, token);
    }

    private static async Task<bool> IsUnavailableAsync(IRentalTransaction tx, RentalPeriod period, CancellationToken token) =>
        await tx.HasHandoverConflictAsync(period, token) ||
        (await tx.GetUnavailablePeriodsAsync(token)).Any(period.Overlaps);

    private static async Task<bool> ExpireIfPastStartAsync(
        IRentalTransaction tx, RentalRequest request, DateTimeOffset now, CancellationToken token)
    {
        if (request.Status != RentalRequestStatus.Pending || request.Terms.Period.Start >= VietnamCalendar.Today(now))
            return false;

        await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
        await StageNoticeAsync(tx, request, RentalNotificationEvent.Expired, now, token);
        return true;
    }

    private static async Task ExpireDepositAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, DateTimeOffset now, CancellationToken token)
    {
        await tx.SaveDepositAsync(deposit.Transition(RentalDepositStatus.Expired, now), token);
        await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
        await StageNoticeAsync(tx, request, RentalNotificationEvent.DepositExpired, now, token);
        await StageNoticeAsync(tx, request, RentalNotificationEvent.ReleasedUnpaid, now, token);
    }

    private static async Task RejectRequestAsync(
        IRentalTransaction tx, RentalRequest request, DateTimeOffset now, string reason, CancellationToken token)
    {
        await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Rejected, now, reason), token);
        await StageNoticeAsync(tx, request, RentalNotificationEvent.Rejected, now, token);
    }

    private static Task<RentalListing?> GetListingAsync(
        IRentalTransaction tx, RentalRequest request, CancellationToken token) =>
        tx.GetListingAsync(request.ApplicantUserId, request.Terms.Period, request.Terms.Occupants, token);

    private static async Task<bool> CanActAsLandlordAsync(
        IRentalTransaction tx, RentalRequest request, RentalListing? listing, Guid actorId, CancellationToken token) =>
        actorId != Guid.Empty && actorId == request.LandlordUserId && actorId == listing?.OwnerUserId &&
        await tx.HasWorkspaceAccessAsync(actorId, RentalWorkspace.Landlord, token);

    private static async Task<bool> CanActAsTenantAsync(
        IRentalTransaction tx, RentalRequest request, Guid actorId, CancellationToken token) =>
        actorId != Guid.Empty && actorId == request.ApplicantUserId &&
        await tx.HasWorkspaceAccessAsync(actorId, RentalWorkspace.Tenant, token);

    private static async Task<bool> CanAccessAsync(
        IRentalTransaction tx, RentalRequest request, Guid actorId, RentalWorkspace workspace, CancellationToken token) =>
        workspace switch
        {
            RentalWorkspace.Tenant => await CanActAsTenantAsync(tx, request, actorId, token),
            RentalWorkspace.Landlord when actorId == request.LandlordUserId =>
                await CanActAsLandlordAsync(tx, request, await GetListingAsync(tx, request, token), actorId, token),
            _ => false
        };

    private static Task StageNoticeAsync(IRentalTransaction tx, RentalRequest request, RentalNotificationEvent source,
        DateTimeOffset now, CancellationToken token, DateTimeOffset? deadline = null, Guid? transactionId = null)
    {
        var (kind, recipient, workspace) = source switch
        {
            RentalNotificationEvent.Requested => (RentalNotificationKind.RentalRequested, request.LandlordUserId, RentalWorkspace.Landlord),
            RentalNotificationEvent.Withdrawn => (RentalNotificationKind.RentalWithdrawn, request.LandlordUserId, RentalWorkspace.Landlord),
            RentalNotificationEvent.ReleasedUnpaid => (RentalNotificationKind.RentalDepositExpired, request.LandlordUserId, RentalWorkspace.Landlord),
            RentalNotificationEvent.Accepted or RentalNotificationEvent.Rejected or RentalNotificationEvent.Expired =>
                (RentalNotificationKind.RentalResult, request.ApplicantUserId, RentalWorkspace.Tenant),
            RentalNotificationEvent.DepositDue => (RentalNotificationKind.DepositDue, request.ApplicantUserId, RentalWorkspace.Tenant),
            _ => (RentalNotificationKind.DepositReconciled, request.ApplicantUserId, RentalWorkspace.Tenant)
        };
        return tx.StageNotificationOnceAsync(new(new(request.Id, source, transactionId), kind, recipient, workspace, now, deadline), token);
    }

    private static async Task<DepositReconciliation?> ReadEvidenceAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, CancellationToken token)
    {
        if (request.Id == Guid.Empty || deposit.RentalRequestId != request.Id || !IsValidMoney(request.Terms.DepositAmount))
            return null;

        var read = await tx.ReadDepositReconciliationAsync(request.Id, token);
        token.ThrowIfCancellationRequested();
        return read;
    }

    // Validate the entire snapshot before any effect. Filtering malformed rows could make a paid
    // obligation look unpaid, or let one of two conflicting copies authorize a contract.
    private static DepositReconciliation? ValidateEvidence(
        RentalRequest request, RentalDeposit deposit, DepositReconciliation? read, DateTimeOffset now)
    {
        if (read is null || read.RentalRequestId != request.Id)
            return null;
        if (read is ClosedIntakePendingReview)
            return read;
        if (read is not DepositSnapshot evidence || evidence.Transactions is null)
            return null;

        var receipts = new Dictionary<Guid, ReconciledDepositTransaction>();
        foreach (var receipt in evidence.Transactions)
        {
            if (receipt is null || receipt.Id == Guid.Empty || receipt.RentalRequestId != request.Id || receipt.ReceivedAt == default ||
                receipt.ReconciledAt < receipt.ReceivedAt || receipt.ReconciledAt > now ||
                (!receipts.TryAdd(receipt.Id, receipt) && receipts[receipt.Id] != receipt))
                return null;
        }

        var paid = deposit.Status is RentalDepositStatus.Held or RentalDepositStatus.Settled;
        if (paid != evidence.AcceptedTransactionId.HasValue)
            return null;
        if (evidence.AcceptedTransactionId is Guid accepted &&
            (!receipts.TryGetValue(accepted, out var linked) ||
             !IsEligible(linked, request, deposit, evidence.WasUnresolvedAtPaymentDeadline)))
            return null;

        return evidence with { Transactions = [.. receipts.Values.OrderBy(r => r.ReconciledAt).ThenBy(r => r.Id)] };
    }

    private static bool IsEligible(ReconciledDepositTransaction receipt, RentalRequest request, RentalDeposit deposit,
        bool wasUnresolvedAtDeadline) =>
        receipt.Amount == request.Terms.DepositAmount && IsInPaymentWindow(receipt, deposit) &&
        IsWithinReconciliationWindow(receipt, deposit, wasUnresolvedAtDeadline);

    private static bool IsWithinReconciliationWindow(ReconciledDepositTransaction receipt, RentalDeposit deposit,
        bool wasUnresolvedAtDeadline) =>
        receipt.ReconciledAt <= deposit.PaymentDeadlineAt ||
        (wasUnresolvedAtDeadline && !deposit.HasReconciliationWindowEnded(receipt.ReconciledAt));

    private static bool IsInPaymentWindow(ReconciledDepositTransaction receipt, RentalDeposit deposit) =>
        receipt.ReceivedAt >= deposit.CreatedAt && receipt.ReceivedAt <= deposit.PaymentDeadlineAt &&
        receipt.ReconciledAt >= receipt.ReceivedAt;

    internal static RentalTerms? Snapshot(RentalPeriod period, int occupants, RentalOffer? offer, int? maxOccupants, DateOnly today)
    {
        var (start, end) = period;
        if (offer is null || start < today || end <= start || occupants <= 0 ||
            occupants > maxOccupants || offer.PaymentDay is < 1 or > 28 ||
            !IsValidMoney(offer.MonthlyRent) || offer.MinimumMonths <= 0 || offer.MaximumMonths < offer.MinimumMonths)
            return null;

        var monthsRemaining = (9999 - start.Year) * 12 + 12 - start.Month;
        if (offer.MinimumMonths > monthsRemaining || end < start.AddMonths(offer.MinimumMonths) ||
            (offer.MaximumMonths is int maximum && maximum <= monthsRemaining && end > start.AddMonths(maximum)))
            return null;

        var deposit = offer.DepositAmount;
        if (!IsValidMoney(deposit))
            return null;

        return new(period, occupants, offer.MonthlyRent, deposit, offer.PaymentDay, offer.Rules);
    }

    private static bool IsValidMoney(decimal amount) =>
        amount is > 0 and <= 999_999_999_999.99m && decimal.Round(amount, 2) == amount;
}
