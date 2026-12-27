using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal enum DepositPaymentState { NoEvidence, UnresolvedRequest, ReconciliationRequired }

internal sealed partial class PaymentStore
{
    // Read-only hints. A mismatched reference is covered by the original request and the reported ID.
    public async Task<IReadOnlySet<Guid>> FindSignaledDepositsAsync(Guid[] rentalRequestIds, CancellationToken token)
    {
        await using var owned = intake is not null && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
            : null;
        IReadOnlySet<Guid>? blocked = null;
        if (intake is not null)
        {
            // Tenant pages already own a repeatable-read snapshot. Only hints may use it.
            if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel is not
                (IsolationLevel.ReadCommitted or IsolationLevel.RepeatableRead))
                throw new InvalidOperationException("Expected a read committed or repeatable read transaction.");
            // A classification committed between reads must be visible on at least one side.
            blocked = await CheckedIntake().FindDepositsAsync(db, rentalRequestIds, token)
                ?? throw new InvalidOperationException("Missing payment intake coverage.");
        }

        var requested = db.Set<PaymentRequestRow>()
            .Where(row => row.RentalDepositId.HasValue && rentalRequestIds.Contains(row.RentalDepositId.Value))
            .Select(row => row.RentalDepositId!.Value);
        var reported = db.Set<BankTransactionRow>()
            .Where(row => row.ReportedDepositId.HasValue && rentalRequestIds.Contains(row.ReportedDepositId.Value))
            .Select(row => row.ReportedDepositId!.Value);
        var conflicts = db.Set<BankTransactionConflictRow>()
            .Where(row => row.ReportedDepositId.HasValue && rentalRequestIds.Contains(row.ReportedDepositId.Value))
            .Select(row => row.ReportedDepositId!.Value);
        var signals = await requested.Union(reported).Union(conflicts).ToHashSetAsync(token);
        if (blocked is not null)
            signals.UnionWith(rentalRequestIds.Where(blocked.Contains));
        if (owned is not null)
            await owned.CommitAsync(token);
        return signals;
    }

    // These signals alone cannot confirm payment or authorize release of a reservation.
    public async Task<DepositPaymentState> ReadDepositStateAsync(Guid rentalRequestId, CancellationToken token)
    {
        RequireTransaction();
        var deposit = await db.Set<RentalDepositRow>()
            .FromSql($"""SELECT * FROM "RentalDeposits" WHERE "RentalRequestId" = {rentalRequestId} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (deposit is null)
            throw new InvalidOperationException("Expected an existing rental deposit.");

        // Take a fresh ReadCommitted snapshot after waiting for OpenAsync or ObserveAsync.
        // A mismatched transfer concerns both the reported deposit and the one identified by reference.
        var requests = db.Set<PaymentRequestRow>().Where(row => row.RentalDepositId == rentalRequestId);
        if (await BlocksDepositAsync(rentalRequestId, token) ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.ReportedDepositId == rentalRequestId ||
            requests.Any(request => request.Id == row.PaymentRequestId), token) ||
            await db.Set<BankTransactionConflictRow>().AnyAsync(row => row.ReportedDepositId == rentalRequestId ||
                requests.Any(request => request.Id == row.PaymentRequestId), token))
            return DepositPaymentState.ReconciliationRequired;

        return await requests.AnyAsync(token) ? DepositPaymentState.UnresolvedRequest : DepositPaymentState.NoEvidence;
    }
}
