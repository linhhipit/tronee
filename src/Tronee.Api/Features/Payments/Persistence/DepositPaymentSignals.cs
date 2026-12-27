using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class DepositPaymentSignals(PaymentStore store) : IDepositPaymentSignals
{
    internal bool IsClosedFor(TroneeDbContext context) => store.IsClosedFor(context);

    public Task<IReadOnlySet<Guid>> FindSignaledDepositsAsync(Guid[] rentalRequestIds, CancellationToken token) =>
        store.FindSignaledDepositsAsync(rentalRequestIds, token);

    public async Task<bool> HasSignalAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
        await store.ReadDepositStateAsync(rentalRequestId, cancellationToken) != DepositPaymentState.NoEvidence;
}
