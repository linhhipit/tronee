using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

internal sealed class ContractStoreFixture(RentalFixture rentals) : IContractStore
{
    internal Dictionary<Guid, RentalContract> Contracts { get; } = [];
    internal int Saves { get; private set; }
    internal List<ContractEvent> Events { get; } = [];

    public Task<IContractTransaction> LoadAsync(IRentalTransaction rental, Guid rentalRequestId,
        CancellationToken cancellationToken)
    {
        Assert.Equal(("request", rentalRequestId), rentals.LockOperations[^1]);
        Assert.Equal(("target", rentals.Requests[rentalRequestId].Target.Id), rentals.LockOperations[^2]);
        return Task.FromResult<IContractTransaction>(new Transaction(this, rental, rentals, rentalRequestId));
    }

    private sealed class Transaction(ContractStoreFixture store, IRentalTransaction rental, RentalFixture rentals,
        Guid id) : IContractTransaction
    {
        public Guid RentalRequestId => id;
        public IRentalTransaction Rental => rental;
        public DateTimeOffset? StoredSigningDeadline => Contract?.Session?.Deadline;
        public RentalContract? Contract => store.Contracts.GetValueOrDefault(id);

        public void Create(RentalContract contract) => store.Contracts.Add(id, contract);

        public Task SaveAsync(CancellationToken cancellationToken)
        {
            store.Saves++;
            if (Contract is { } contract)
                rentals.Resolutions[id] = contract.SigningResolution;
            return Task.CompletedTask;
        }

        public void Enqueue(ContractEvent intent) => store.Events.Add(intent);
    }
}
