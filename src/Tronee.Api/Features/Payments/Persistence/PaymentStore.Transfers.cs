using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal enum ObservationResult { Recorded, Replay, Conflict }
internal sealed record Observation(Guid Id, ObservationResult Result, TransferReview Review);

internal sealed partial class PaymentStore
{
    // The caller authenticates the source and resolves its immutable connection before starting the transaction.
    // A conflicting replay must go to reconciliation. Never overwrite the first bank record.
    public async Task<Observation> ObserveAsync(Transfer transfer, TimeProvider clock, CancellationToken token)
    {
        RequireTransaction();
        if (transfer.ConnectionId == Guid.Empty || string.IsNullOrWhiteSpace(transfer.ExternalTransactionId) ||
            transfer.OccurredAt == default || transfer.Amount <= 0 || string.IsNullOrWhiteSpace(transfer.Currency) ||
            !Enum.IsDefined(transfer.Direction))
            throw new ArgumentException("Incomplete bank transaction.", nameof(transfer));

        var occurred = PaymentInstant.Split(transfer.OccurredAt);
        await LockAsync($"payment-transfer:{transfer.ConnectionId:N}:{transfer.ExternalTransactionId}", token);
        var transactions = db.Set<BankTransactionRow>().AsNoTracking();
        var prior = await (
            from row in transactions
            where row.ConnectionId == transfer.ConnectionId && row.ExternalTransactionId == transfer.ExternalTransactionId
            join linked in db.Set<PaymentRequestRow>().AsNoTracking() on row.PaymentRequestId equals linked.Id into requests
            from linked in requests.DefaultIfEmpty()
            select new { Row = row, Request = linked }).SingleOrDefaultAsync(token);
        if (prior is not null)
        {
            var replay = Replay(prior.Row, prior.Request, transfer, occurred.MicrosecondUtc);
            if (replay.Result != ObservationResult.Conflict)
                return replay;

            // The transfer lock serializes this exact comparison and insert, including the first variant.
            // Receipt time and the resolved request are local facts, not part of source identity.
            if (await db.Set<BankTransactionConflictRow>().AnyAsync(row =>
                row.BankTransactionId == prior.Row.Id && row.ReferenceCode == transfer.ReferenceCode &&
                row.ReportedInvoiceId == transfer.Scope.InvoiceId && row.ReportedRevision == transfer.Scope.Revision &&
                row.ReportedDepositId == transfer.Scope.RentalDepositId && row.Amount == transfer.Amount &&
                row.Direction == transfer.Direction && row.Currency == transfer.Currency &&
                row.OccurredAtMicrosecondUtc == occurred.MicrosecondUtc &&
                row.OccurredAtTickRemainder == occurred.TickRemainder, token))
                return replay;
        }

        PaymentRequestRow? request = null;
        if (!string.IsNullOrWhiteSpace(transfer.ReferenceCode))
        {
            await LockReferenceAsync(transfer.ConnectionId, transfer.ReferenceCode, token);
            request = await db.Set<PaymentRequestRow>().AsNoTracking().SingleOrDefaultAsync(row =>
                row.ConnectionId == transfer.ConnectionId && row.ReferenceCode == transfer.ReferenceCode, token);
        }

        var observedAt = clock.GetUtcNow();
        var observed = PaymentInstant.Split(observedAt);
        var (invoice, deposit) = await LockObligationsAsync(request, [transfer.Scope], token);
        if (prior is not null)
        {
            db.Add(new BankTransactionConflictRow
            {
                Id = Guid.NewGuid(),
                BankTransactionId = prior.Row.Id,
                PaymentRequestId = request?.Id,
                ReferenceCode = transfer.ReferenceCode,
                ReportedInvoiceId = transfer.Scope.InvoiceId,
                ReportedRevision = transfer.Scope.Revision,
                ReportedDepositId = transfer.Scope.RentalDepositId,
                Direction = transfer.Direction,
                Amount = transfer.Amount,
                Currency = transfer.Currency,
                OccurredAtMicrosecondUtc = occurred.MicrosecondUtc,
                OccurredAtTickRemainder = occurred.TickRemainder,
                ObservedAtMicrosecondUtc = observed.MicrosecondUtc,
                ObservedAtTickRemainder = observed.TickRemainder
            });
            await db.SaveChangesAsync(token);
            return new(prior.Row.Id, ObservationResult.Conflict, TransferReview.Mismatch);
        }

        var review = Review(request, transfer, observedAt, invoice, deposit);
        if (review == TransferReview.Candidate &&
            await transactions.AnyAsync(row => row.PaymentRequestId == request!.Id, token))
            review = TransferReview.Additional;

        var entry = new BankTransactionRow
        {
            Id = Guid.NewGuid(),
            ConnectionId = transfer.ConnectionId,
            ExternalTransactionId = transfer.ExternalTransactionId,
            Direction = transfer.Direction,
            Amount = transfer.Amount,
            Currency = transfer.Currency,
            OccurredAtMicrosecondUtc = occurred.MicrosecondUtc,
            OccurredAtTickRemainder = occurred.TickRemainder,
            ObservedAtMicrosecondUtc = observed.MicrosecondUtc,
            ObservedAtTickRemainder = observed.TickRemainder,
            PaymentRequestId = request?.Id,
            ReferenceCode = transfer.ReferenceCode,
            ReportedInvoiceId = transfer.Scope.InvoiceId,
            ReportedRevision = transfer.Scope.Revision,
            ReportedDepositId = transfer.Scope.RentalDepositId,
            Review = review
        };
        db.Add(entry);
        await db.SaveChangesAsync(token);
        return new(entry.Id, ObservationResult.Recorded, review);
    }

    private static Observation Replay(BankTransactionRow prior, PaymentRequestRow? request, Transfer transfer,
        DateTimeOffset incomingBase)
    {
        // A legacy timestamp without a remainder can disprove equality, never establish it.
        var occurredAt = PaymentInstant.Restore(prior.OccurredAtMicrosecondUtc, prior.OccurredAtTickRemainder);
        var differentTime = occurredAt is { } exact
            ? exact != transfer.OccurredAt
            : prior.OccurredAtMicrosecondUtc != incomingBase;
        if (differentTime || !prior.MatchesExceptTime(transfer))
            return new(prior.Id, ObservationResult.Conflict, TransferReview.Mismatch);

        if (occurredAt is null)
            throw new InvalidOperationException("Unknown OccurredAt precision.");

        _ = prior.ObservedAt;
        if (request is not null && request.RestoreCreatedAt() is null && prior.Review != TransferReview.Unavailable)
            throw new InvalidOperationException("Unknown CreatedAt precision.");

        return new(prior.Id, ObservationResult.Replay, prior.Review);
    }

    private async Task<(InvoiceRow?, RentalDepositRow?)> LockObligationsAsync(
        PaymentRequestRow? request, IReadOnlyCollection<PaymentScope> scopes, CancellationToken token)
    {
        // Readers block on every reported ID, even for malformed scopes or stale revisions.
        // Lock invoices before deposits and sort within each table so crossed references cannot invert the order.
        InvoiceRow? invoice = null;
        foreach (var id in OrderedIds(request?.InvoiceId, scopes.Select(scope => scope.InvoiceId)))
        {
            await InvoiceStore.LockIssuanceAsync(db, id, token);
            var locked = await LockInvoiceAsync(id, token);
            if (request?.InvoiceId == id)
                invoice = locked;
        }

        RentalDepositRow? deposit = null;
        foreach (var id in OrderedIds(request?.RentalDepositId, scopes.Select(scope => scope.RentalDepositId)))
        {
            // A missing row cannot be locked. Serialize with SaveDepositAsync before taking a fresh snapshot.
            await LockAsync($"payment-deposit:{id:N}", token);
            var locked = await db.Set<RentalDepositRow>()
                .FromSql($"""SELECT * FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (request?.RentalDepositId == id)
                deposit = locked;
        }

        return (invoice, deposit);
    }

    private static TransferReview Review(PaymentRequestRow? request, Transfer transfer,
        DateTimeOffset observedAt, InvoiceRow? invoice, RentalDepositRow? deposit)
    {
        if (request is null)
            return TransferReview.Unmatched;

        // Keep the evidence and both reconciliation signals without inferring timeliness.
        if (request.RestoreCreatedAt() is not { } createdAt)
            return TransferReview.Unavailable;

        DateTimeOffset? deadline = null;
        if (request.InvoiceId is not null)
        {
            if (invoice is not { Status: InvoiceStatus.Unpaid, EditingStartedAt: null } || invoice.Revision != request.Revision)
                return TransferReview.Unavailable;
        }
        else
        {
            if (deposit is not { Status: RentalDepositStatus.PendingPayment })
                return TransferReview.Unavailable;
            deadline = deposit.PaymentDeadlineAt;
        }
        return transfer.OccurredAt > observedAt ? TransferReview.Mismatch :
            transfer.Assess(request.ConnectionId, request.ReferenceCode, request.Scope(), request.Amount, createdAt, deadline);
    }

    private static IEnumerable<Guid> OrderedIds(Guid? requested, IEnumerable<Guid?> reported) =>
        reported.Prepend(requested).OfType<Guid>().Distinct().Order();
}
