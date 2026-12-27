namespace Tronee.Api.Features.Rental.Application;

internal interface IDepositPaymentSignals
{
    // Lock the deposit in the caller's transaction. Absence does not prove nonpayment.
    Task<bool> HasSignalAsync(Guid rentalRequestId, CancellationToken cancellationToken);
}
