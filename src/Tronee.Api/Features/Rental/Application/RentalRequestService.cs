using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record RentalActor(Guid UserId, bool HasValidKyc);
internal sealed record SubmitRentalRequest(RentalTarget Target, RentalPeriod Period, int Occupants);

internal enum RentalOutcome
{
    Submitted, Accepted, Rejected, Cancelled, Expired, AwaitingPayment, VerifyingPayment, Held, SigningFinalized,
    NotFound, Forbidden, InvalidTerms, Unavailable, MissingContractData, InvalidState, WithdrawalBlocked, TransactionNotReconciled
}

internal sealed record RentalResult(RentalOutcome Outcome, Guid? RentalRequestId = null);

internal sealed class RentalRequestService(IRentalRepository repository, TimeProvider clock)
{
    public Task<RentalResult> SubmitAsync(RentalActor actor, SubmitRentalRequest input, CancellationToken token = default)
    {
        if (actor.UserId == Guid.Empty || !actor.HasValidKyc)
            return Task.FromResult(new RentalResult(RentalOutcome.Forbidden));

        return repository.ForTargetAsync(input.Target, async tx =>
        {
            var now = clock.GetUtcNow();
            var listing = await tx.GetListingAsync(actor.UserId, input.Period, input.Occupants, token);
            if (listing is null || !listing.CanReceiveRentalRequests)
                return new RentalResult(RentalOutcome.Unavailable);
            if (listing.OwnerUserId == actor.UserId)
                return new RentalResult(RentalOutcome.Forbidden);

            var terms = Snapshot(input, listing.Offer, listing.MaxOccupants, VietnamCalendar.Today(now));
            if (terms is null)
                return new RentalResult(RentalOutcome.InvalidTerms);
            if (await IsUnavailableAsync(tx, terms.Period, token))
                return new RentalResult(RentalOutcome.Unavailable);

            var request = new RentalRequest(Guid.NewGuid(), input.Target, actor.UserId, terms, now);
            await tx.SaveRequestAsync(request, token);
            return new RentalResult(RentalOutcome.Submitted, request.Id);
        }, token);
    }

    public Task<RentalResult> AcceptAsync(Guid id, Guid landlordId, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            var listing = await tx.GetListingAsync(request.ApplicantUserId, request.Terms.Period, request.Terms.Occupants, token);
            if (listing is null || listing.OwnerUserId != landlordId)
                return RentalOutcome.Forbidden;
            if (request.Status == RentalRequestStatus.Accepted)
                return RentalOutcome.Accepted;
            if (request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Pending)
                return RentalOutcome.InvalidState;
            if (!listing.CanReceiveRentalRequests || request.Terms.Occupants > listing.MaxOccupants ||
                await IsUnavailableAsync(tx, request.Terms.Period, token))
                return RentalOutcome.Unavailable;
            if (!listing.HasRequiredContractData)
                return RentalOutcome.MissingContractData;

            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Accepted, now), token);
            await tx.SaveDepositAsync(RentalDeposit.Open(id, now), token);
            return RentalOutcome.Accepted;
        }, token);

    public Task<RentalResult> RejectAsync(Guid id, Guid landlordId, string reason, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            var listing = await tx.GetListingAsync(request.ApplicantUserId, request.Terms.Period, request.Terms.Occupants, token);
            if (listing is null || listing.OwnerUserId != landlordId)
                return RentalOutcome.Forbidden;
            if (request.Status == RentalRequestStatus.Rejected)
                return RentalOutcome.Rejected;
            if (request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;
            if (request.Status != RentalRequestStatus.Pending || string.IsNullOrWhiteSpace(reason))
                return RentalOutcome.InvalidState;

            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Rejected, now, reason.Trim()), token);
            return RentalOutcome.Rejected;
        }, token);

    public Task<RentalResult> WithdrawAsync(Guid id, Guid applicantId, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            if (request.ApplicantUserId != applicantId)
                return RentalOutcome.Forbidden;
            if (request.Status == RentalRequestStatus.Cancelled)
                return RentalOutcome.Cancelled;
            if (request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token))
                return RentalOutcome.Expired;

            if (request.Status == RentalRequestStatus.Accepted)
            {
                var deposit = await tx.GetDepositAsync(id, token);
                if (deposit?.Status != RentalDepositStatus.PendingPayment)
                    return RentalOutcome.WithdrawalBlocked;
                if (now >= deposit.PaymentDeadlineAt)
                {
                    var resolution = await ReconcileAsync(tx, request, deposit, null, now, token);
                    return resolution == RentalOutcome.Expired ? resolution : RentalOutcome.WithdrawalBlocked;
                }

                var evidence = await tx.ReadDepositReconciliationAsync(id, token);
                if (evidence.HasUnresolvedTransfer || evidence.Transactions.Any(receipt =>
                    receipt.Id != Guid.Empty && receipt.RentalRequestId == id && receipt.ReconciledAt <= now &&
                    IsEligible(receipt, request, deposit, evidence.WasUnresolvedAtPaymentDeadline)))
                    return RentalOutcome.WithdrawalBlocked;

                await tx.SaveDepositAsync(deposit.Transition(RentalDepositStatus.Cancelled, now), token);
            }
            else if (request.Status != RentalRequestStatus.Pending)
            {
                return RentalOutcome.InvalidState;
            }

            await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Cancelled, now), token);
            return RentalOutcome.Cancelled;
        }, token);

    public Task<RentalResult> ReconcileDepositAsync(Guid id, CancellationToken token = default) =>
        ReconcileAsync(id, null, token);

    // T08 calls after its reconciled evidence is available to the transaction.
    public Task<RentalResult> ApplyReconciledTransactionAsync(Guid id, Guid transactionId, CancellationToken token = default) =>
        ReconcileAsync(id, transactionId, token);

    private Task<RentalResult> ReconcileAsync(Guid id, Guid? transactionId, CancellationToken token) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            var deposit = await tx.GetDepositAsync(id, token);
            return deposit is null
                ? RentalOutcome.InvalidState
                : await ReconcileAsync(tx, request, deposit, transactionId, now, token);
        }, token);

    private static async Task<RentalOutcome> ReconcileAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, Guid? transactionId,
        DateTimeOffset now, CancellationToken token)
    {
        var id = request.Id;
        var reconciliation = await tx.ReadDepositReconciliationAsync(id, token);
        var receipts = reconciliation.Transactions
            .Where(r => r.Id != Guid.Empty && r.RentalRequestId == id && r.ReconciledAt <= now)
            .OrderBy(r => r.ReconciledAt).ThenBy(r => r.Id).ToArray();
        if (transactionId is Guid transaction && !receipts.Any(receipt => receipt.Id == transaction))
            return RentalOutcome.TransactionNotReconciled;

        var accepted = await tx.GetAcceptedTransactionAsync(id, token);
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
            await tx.EnqueueContractOnceAsync(new(id, request.Target, request.ApplicantUserId, request.Terms), token);

            Task RecordExceptionAsync(DepositExceptionReason reason) =>
                tx.RecordDepositExceptionOnceAsync(new(id, receipt.Id, reason), token);
        }

        if (request.Status == RentalRequestStatus.Expired)
            return RentalOutcome.Expired;
        if (request.Status == RentalRequestStatus.Cancelled)
            return RentalOutcome.Cancelled;
        if (deposit.Status == RentalDepositStatus.Held)
            return RentalOutcome.Held;
        if (request.Status != RentalRequestStatus.Accepted || deposit.Status != RentalDepositStatus.PendingPayment)
            return RentalOutcome.InvalidState;
        if (now >= deposit.ReconciliationEndsAt || (now >= deposit.PaymentDeadlineAt &&
            (!reconciliation.HasUnresolvedTransfer || !reconciliation.WasUnresolvedAtPaymentDeadline)))
        {
            await ExpireDepositAsync(tx, request, deposit, now, token);
            return RentalOutcome.Expired;
        }

        return reconciliation.HasUnresolvedTransfer ? RentalOutcome.VerifyingPayment : RentalOutcome.AwaitingPayment;
    }

    public Task<RentalResult> ExpirePendingAsync(Guid id, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
            request.Status == RentalRequestStatus.Expired || await ExpireIfPastStartAsync(tx, request, now, token)
                ? RentalOutcome.Expired
                : RentalOutcome.InvalidState, token);

    public Task<RentalResult> ApplySigningResolutionAsync(Guid id, CancellationToken token = default) =>
        OnRequestAsync(id, async (tx, request, now) =>
        {
            if (request.Status == RentalRequestStatus.Expired)
                return RentalOutcome.Expired;
            var deposit = await tx.GetDepositAsync(id, token);
            if (request.Status != RentalRequestStatus.Accepted ||
                deposit?.Status is not (RentalDepositStatus.Held or RentalDepositStatus.Settled))
                return RentalOutcome.InvalidState;

            var resolution = await tx.GetSigningResolutionAsync(id, token);
            if (resolution == SigningResolution.ExpiredConfirmed)
            {
                await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
                return RentalOutcome.Expired;
            }
            if (resolution != SigningResolution.Finalized)
                return RentalOutcome.Held;

            var pending = await tx.GetPendingRequestsAsync(token);
            foreach (var competitor in pending.Where(r => r.Target == request.Target &&
                         r.Status == RentalRequestStatus.Pending && r.Terms.Period.Overlaps(request.Terms.Period)))
            {
                if (!await ExpireIfPastStartAsync(tx, competitor, now, token))
                    await tx.SaveRequestAsync(competitor.Transition(RentalRequestStatus.Rejected, now, "Khoảng thuê không còn khả dụng."), token);
            }
            return RentalOutcome.SigningFinalized;
        }, token);

    private async Task<RentalResult> OnRequestAsync(
        Guid id, Func<IRentalTransaction, RentalRequest, DateTimeOffset, Task<RentalOutcome>> operation, CancellationToken token)
    {
        var target = await repository.FindTargetAsync(id, token);
        if (target is null)
            return new(RentalOutcome.NotFound);

        return await repository.ForTargetAsync(target, async tx =>
        {
            var request = await tx.GetRequestAsync(id, token);
            if (request is null || request.Target != target)
                return new RentalResult(RentalOutcome.NotFound);

            var result = await operation(tx, request, clock.GetUtcNow());
            return new RentalResult(result, id);
        }, token);
    }

    private static async Task<bool> IsUnavailableAsync(IRentalTransaction tx, RentalPeriod period, CancellationToken token) =>
        (await tx.GetUnavailablePeriodsAsync(token)).Any(period.Overlaps);

    private static async Task<bool> ExpireIfPastStartAsync(
        IRentalTransaction tx, RentalRequest request, DateTimeOffset now, CancellationToken token)
    {
        if (request.Status != RentalRequestStatus.Pending || request.Terms.Period.Start >= VietnamCalendar.Today(now))
            return false;

        await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
        return true;
    }

    private static async Task ExpireDepositAsync(
        IRentalTransaction tx, RentalRequest request, RentalDeposit deposit, DateTimeOffset now, CancellationToken token)
    {
        await tx.SaveDepositAsync(deposit.Transition(RentalDepositStatus.Expired, now), token);
        await tx.SaveRequestAsync(request.Transition(RentalRequestStatus.Expired, now), token);
    }

    private static bool IsEligible(ReconciledDepositTransaction receipt, RentalRequest request, RentalDeposit deposit,
        bool wasUnresolvedAtDeadline) =>
        receipt.Amount == request.Terms.DepositAmount && IsInPaymentWindow(receipt, deposit) &&
        IsWithinReconciliationWindow(receipt, deposit, wasUnresolvedAtDeadline);

    private static bool IsWithinReconciliationWindow(ReconciledDepositTransaction receipt, RentalDeposit deposit,
        bool wasUnresolvedAtDeadline) =>
        receipt.ReconciledAt <= deposit.PaymentDeadlineAt || (wasUnresolvedAtDeadline && receipt.ReconciledAt < deposit.ReconciliationEndsAt);

    private static bool IsInPaymentWindow(ReconciledDepositTransaction receipt, RentalDeposit deposit) =>
        receipt.ReceivedAt >= deposit.CreatedAt && receipt.ReceivedAt <= deposit.PaymentDeadlineAt &&
        receipt.ReconciledAt >= receipt.ReceivedAt;

    private static RentalTerms? Snapshot(SubmitRentalRequest input, RentalOffer? offer, int? maxOccupants, DateOnly today)
    {
        var (start, end) = input.Period;
        if (offer is null || start < today || end <= start || input.Occupants <= 0 ||
            input.Occupants > maxOccupants || offer.PaymentDay is < 1 or > 28 ||
            !IsValidMoney(offer.MonthlyRent) || offer.MinimumMonths <= 0 || offer.MaximumMonths < offer.MinimumMonths)
            return null;

        var monthsRemaining = (9999 - start.Year) * 12 + 12 - start.Month;
        if (offer.MinimumMonths > monthsRemaining || end < start.AddMonths(offer.MinimumMonths) ||
            (offer.MaximumMonths is int maximum && maximum <= monthsRemaining && end > start.AddMonths(maximum)))
            return null;

        var deposit = offer.Deposit switch
        {
            DepositPolicy.FixedAmount fixedAmount => fixedAmount.Amount,
            DepositPolicy.ByRentMonths { Months: > 0 } rentMonths => offer.MonthlyRent * rentMonths.Months,
            _ => 0
        };
        if (!IsValidMoney(deposit))
            return null;

        return new(input.Period, input.Occupants, offer.MonthlyRent, deposit, offer.PaymentDay,
            string.IsNullOrWhiteSpace(offer.RulesText) ? null : offer.RulesText);
    }

    private static bool IsValidMoney(decimal amount) =>
        amount is > 0 and <= 999_999_999_999.99m && decimal.Round(amount, 2) == amount;
}
