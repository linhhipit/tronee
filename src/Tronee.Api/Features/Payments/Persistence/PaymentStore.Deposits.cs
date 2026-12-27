using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal enum DepositPaymentState { NoEvidence, UnresolvedRequest, ReconciliationRequired }

internal sealed partial class PaymentStore
{
    // Read-only hints. A mismatched reference is covered by the original request and the reported ID.
    public async Task<IReadOnlySet<Guid>> FindSignaledDepositsAsync(Guid[] rentalRequestIds, CancellationToken token)
    {
        var requested = db.Set<PaymentRequestRow>()
            .Where(row => row.RentalDepositId.HasValue && rentalRequestIds.Contains(row.RentalDepositId.Value))
            .Select(row => row.RentalDepositId!.Value);
        var reported = db.Set<BankTransactionRow>()
            .Where(row => row.ReportedDepositId.HasValue && rentalRequestIds.Contains(row.ReportedDepositId.Value))
            .Select(row => row.ReportedDepositId!.Value);
        var conflicts = db.Set<BankTransactionConflictRow>()
            .Where(row => row.ReportedDepositId.HasValue && rentalRequestIds.Contains(row.ReportedDepositId.Value))
            .Select(row => row.ReportedDepositId!.Value);
        return await requested.Union(reported).Union(conflicts).ToHashSetAsync(token);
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
        if (await db.Set<BankTransactionRow>().AnyAsync(row => row.ReportedDepositId == rentalRequestId ||
            requests.Any(request => request.Id == row.PaymentRequestId), token) ||
            await db.Set<BankTransactionConflictRow>().AnyAsync(row => row.ReportedDepositId == rentalRequestId ||
                requests.Any(request => request.Id == row.PaymentRequestId), token))
            return DepositPaymentState.ReconciliationRequired;

        return await requests.AnyAsync(token) ? DepositPaymentState.UnresolvedRequest : DepositPaymentState.NoEvidence;
    }
}
