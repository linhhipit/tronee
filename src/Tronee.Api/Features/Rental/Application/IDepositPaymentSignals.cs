namespace Tronee.Api.Features.Rental.Application;

internal interface IDepositPaymentSignals
{
    // Read-only hint for authorized tenant records. Never use this to authorize a withdrawal.
    Task<IReadOnlySet<Guid>> FindSignaledDepositsAsync(Guid[] rentalRequestIds, CancellationToken token);

    // Lock the deposit in the caller's transaction. Absence does not prove nonpayment.
    Task<bool> HasSignalAsync(Guid rentalRequestId, CancellationToken cancellationToken);
}
