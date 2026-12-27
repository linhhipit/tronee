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

        // PostgreSQL stores microseconds. Compare replays in the same representation.
        transfer = transfer with { OccurredAt = new DateTimeOffset(transfer.OccurredAt.UtcTicks / 10 * 10, TimeSpan.Zero) };
        await LockAsync($"payment-transfer:{transfer.ConnectionId:N}:{transfer.ExternalTransactionId}", token);
        var transactions = db.Set<BankTransactionRow>().AsNoTracking();
        var prior = await transactions.SingleOrDefaultAsync(row => row.ConnectionId == transfer.ConnectionId &&
            row.ExternalTransactionId == transfer.ExternalTransactionId, token);
        if (prior is not null)
            return prior.Observation() == transfer
                ? new(prior.Id, ObservationResult.Replay, prior.Review)
                : new(prior.Id, ObservationResult.Conflict, TransferReview.Mismatch);

        PaymentRequestRow? request = null;
        if (!string.IsNullOrWhiteSpace(transfer.ReferenceCode))
        {
            await LockReferenceAsync(transfer.ConnectionId, transfer.ReferenceCode, token);
            request = await db.Set<PaymentRequestRow>().AsNoTracking().SingleOrDefaultAsync(row =>
                row.ConnectionId == transfer.ConnectionId && row.ReferenceCode == transfer.ReferenceCode, token);
        }

        var observedAt = clock.GetUtcNow();
        var review = await ReviewAsync(request, transfer, observedAt, token);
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
            OccurredAt = transfer.OccurredAt,
            ObservedAt = observedAt,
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

    private async Task<TransferReview> ReviewAsync(PaymentRequestRow? request, Transfer transfer,
        DateTimeOffset observedAt, CancellationToken token)
    {
        // Readers block on every reported ID, even for malformed scopes or stale revisions.
        // Lock invoices before deposits and sort within each table so crossed references cannot invert the order.
        InvoiceRow? invoice = null;
        foreach (var id in OrderedIds(request?.InvoiceId, transfer.Scope.InvoiceId))
        {
            var locked = await LockInvoiceAsync(id, token);
            if (request?.InvoiceId == id)
                invoice = locked;
        }

        RentalDepositRow? deposit = null;
        foreach (var id in OrderedIds(request?.RentalDepositId, transfer.Scope.RentalDepositId))
        {
            var locked = await db.Set<RentalDepositRow>()
                .FromSql($"""SELECT * FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (request?.RentalDepositId == id)
                deposit = locked;
        }

        if (request is null)
            return TransferReview.Unmatched;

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
            transfer.Assess(request.ConnectionId, request.ReferenceCode, request.Scope(), request.Amount, request.CreatedAt, deadline);
    }

    private static IEnumerable<Guid> OrderedIds(Guid? requested, Guid? reported) =>
        new[] { requested, reported }.OfType<Guid>().Distinct().Order();
}
