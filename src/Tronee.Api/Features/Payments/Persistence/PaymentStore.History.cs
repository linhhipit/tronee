using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed partial class PaymentStore
{
    // Classified reports only. This says nothing about pending intake, authority or locked obligations.
    // The caller owns the transaction and must abort on read failure.
    internal async Task<ConflictReviewEvidence?> ReadClassifiedHistoryAsync(Guid transactionId, CancellationToken token)
    {
        RequireTransaction();
        var transactions = db.Set<BankTransactionRow>().AsNoTracking();
        var key = await transactions.Where(row => row.Id == transactionId)
            .Select(row => new { row.ConnectionId, row.ExternalTransactionId }).SingleOrDefaultAsync(token);
        if (key is null)
            return null;

        // A statement that waits for ObserveAsync still sees its pre-wait snapshot.
        await LockAsync($"payment-transfer:{key.ConnectionId:N}:{key.ExternalTransactionId}", token);

        return await ReadUnderTransferLockAsync(transactionId, key.ConnectionId, key.ExternalTransactionId, token);
    }

    // One classified transfer per caller-owned transaction. Roll back on any failure.
    // A later mapping expands the lock set only. It cannot establish a historical link or authority.
    internal async Task<ConflictReviewEvidence> LockClassifiedHistoryAsync(Guid transactionId, CancellationToken token)
    {
        var history = await ReadClassifiedHistoryAsync(transactionId, token)
            ?? throw new InvalidOperationException("Missing classified transaction.");
        var first = history.Original.Report;
        var rows = history.Variants.Prepend(history.Original);
        var references = rows.Select(row => row.Report.ReferenceCode).OfType<string>()
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var code in references)
            await LockReferenceAsync(first.ConnectionId, code, token);

        // Start a new statement after the last wait to see mappings committed by earlier writers.
        var scopes = await db.Set<PaymentRequestRow>().AsNoTracking()
            .Where(row => row.ConnectionId == first.ConnectionId && references.Contains(row.ReferenceCode))
            .Select(row => new PaymentScope(row.InvoiceId, row.Revision, row.RentalDepositId))
            .ToListAsync(token);
        foreach (var row in rows)
        {
            scopes.Add(row.Report.Scope);
            if (row.Link is { } link)
                scopes.Add(link.Scope);
        }
        await LockObligationsAsync(null, scopes, token);

        var current = await ReadUnderTransferLockAsync(transactionId, first.ConnectionId, first.ExternalTransactionId, token);
        if (history.Original != current.Original || !history.Variants.SequenceEqual(current.Variants))
            throw new InvalidOperationException("Classified history changed. Roll back the transaction.");
        return current;
    }

    private async Task<ConflictReviewEvidence> ReadUnderTransferLockAsync(Guid transactionId,
        Guid connectionId, string externalTransactionId, CancellationToken token)
    {
        var transactions = db.Set<BankTransactionRow>().AsNoTracking();
        var requests = db.Set<PaymentRequestRow>().AsNoTracking();
        var original = await (
            from row in transactions
            where row.Id == transactionId && row.ConnectionId == connectionId &&
                row.ExternalTransactionId == externalTransactionId
            join request in requests on row.PaymentRequestId equals request.Id into links
            from request in links.DefaultIfEmpty()
            select new { Row = row, Request = request }).SingleAsync(token);
        _ = original.Row.ObservedAt;
        var first = HistoryRow(transactionId, original.Row.Observation(), original.Row.PaymentRequestId, original.Request);

        var variants = await (
            from row in db.Set<BankTransactionConflictRow>().AsNoTracking()
            where row.BankTransactionId == transactionId
            join request in requests on row.PaymentRequestId equals request.Id into links
            from request in links.DefaultIfEmpty()
            orderby row.Id
            select new { Row = row, Request = request }).ToListAsync(token);

        return new(first, [.. variants.Select(item =>
        {
            var row = item.Row;
            _ = PaymentInstant.Restore(row.ObservedAtMicrosecondUtc, row.ObservedAtTickRemainder);
            var occurred = PaymentInstant.Restore(row.OccurredAtMicrosecondUtc, row.OccurredAtTickRemainder)
                ?? throw new InvalidOperationException("Unknown conflict OccurredAt precision.");
            var report = new Transfer(connectionId, externalTransactionId, row.ReferenceCode,
                new(row.ReportedInvoiceId, row.ReportedRevision, row.ReportedDepositId),
                row.Amount, row.Currency, row.Direction, occurred);
            return HistoryRow(row.Id, report, row.PaymentRequestId, item.Request);
        })]);
    }

    private static ConflictReviewRow HistoryRow(Guid id, Transfer report, Guid? requestId, PaymentRequestRow? request)
    {
        // A malformed reported scope is still evidence. Only the stored link must describe a valid request.
        if (requestId is null)
            return new(id, report);

        if (request is null || request.Id != requestId || request.Id == Guid.Empty ||
            request.ConnectionId != report.ConnectionId || request.ReferenceCode != report.ReferenceCode ||
            string.IsNullOrWhiteSpace(request.ReferenceCode) || !request.Scope().IsValid)
            throw new InvalidOperationException("Inconsistent payment request link.");

        _ = request.CreatedAt;
        return new(id, report, new(request.Id, request.ConnectionId, request.ReferenceCode, request.Scope()));
    }
}
