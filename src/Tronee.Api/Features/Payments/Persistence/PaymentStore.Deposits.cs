using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal enum DepositPaymentState { NoEvidence, UnresolvedRequest, ReconciliationRequired }

internal sealed partial class PaymentStore
{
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
            requests.Any(request => request.Id == row.PaymentRequestId), token))
            return DepositPaymentState.ReconciliationRequired;

        return await requests.AnyAsync(token) ? DepositPaymentState.UnresolvedRequest : DepositPaymentState.NoEvidence;
    }
}
