using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class DepositPaymentSignals(PaymentStore store) : IDepositPaymentSignals
{
    public Task<IReadOnlySet<Guid>> FindSignaledDepositsAsync(Guid[] rentalRequestIds, CancellationToken token) =>
        store.FindSignaledDepositsAsync(rentalRequestIds, token);

    public async Task<bool> HasSignalAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
        await store.ReadDepositStateAsync(rentalRequestId, cancellationToken) != DepositPaymentState.NoEvidence;
}
