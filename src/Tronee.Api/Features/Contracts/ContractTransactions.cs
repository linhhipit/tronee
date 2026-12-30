using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

internal sealed class ContractTransactions(IRentalRepository rentals, IContractStore contracts)
{
    public ValueTask<TResult> TransactAsync<TResult>(Guid rentalRequestId, Func<IContractTransaction, TResult> change,
        CancellationToken cancellationToken, TResult unavailable = default!) =>
        TransactLockedAsync(rentalRequestId, (tx, _) => Task.FromResult(change(tx)), cancellationToken, unavailable);

    public async ValueTask<TResult> TransactLockedAsync<TResult>(Guid rentalRequestId,
        Func<IContractTransaction, RentalRequest, Task<TResult>> change, CancellationToken cancellationToken,
        TResult unavailable = default!, Func<RentalTarget, Task<TResult>>? onHistoryMismatch = null,
        bool requireMatchingDeadline = false, bool saveContract = true)
    {
        var target = await rentals.FindTargetAsync(rentalRequestId, cancellationToken);
        if (target is null)
        {
            return unavailable;
        }

        return await rentals.ForTargetAsync(target, async tx =>
        {
            await tx.AcquireTargetAsync(target, cancellationToken);
            await tx.LockRequestAsync(rentalRequestId, cancellationToken);
            var request = await tx.GetRequestAsync(rentalRequestId, cancellationToken);
            if (request is null || request.Target != target)
            {
                return unavailable;
            }

            IContractTransaction contract;
            try
            {
                contract = await contracts.LoadAsync(tx, rentalRequestId, cancellationToken);
            }
            catch (InvalidOperationException error) when (onHistoryMismatch is not null &&
                (error is ContractHistoryMismatchException || AppendixChangeCodec.IsUnreadable(error)))
            {
                return await onHistoryMismatch(target);
            }

            // SaveAsync projects the restored session deadline back onto the contract even for a rejected change.
            if (requireMatchingDeadline && contract.StoredSigningDeadline != contract.Contract?.Session?.Deadline)
                return unavailable;

            var result = await change(contract, request);
            if (saveContract)
                await contract.SaveAsync(cancellationToken);
            return result;
        }, cancellationToken);
    }
}

internal sealed class HeldRentalRequestSource : IHeldRentalRequestSource
{
    public async Task<HeldRentalRequest?> FindAsync(IRentalTransaction transaction, RentalRequest request,
        CancellationToken cancellationToken)
    {
        var deposit = await transaction.GetDepositAsync(request.Id, cancellationToken);
        return deposit is not null && GenerateRentalContract.FromHeld(request, deposit) is not null
            ? HeldRentalRequest.From(request) : null;
    }
}
