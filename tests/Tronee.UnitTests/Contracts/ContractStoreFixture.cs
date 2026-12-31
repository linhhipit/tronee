using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

internal sealed class ContractStoreFixture(RentalFixture rentals) : IContractStore
{
    internal Dictionary<Guid, RentalContract> Contracts { get; } = [];
    internal List<DateOnly> IssuedPeriodChecks { get; } = [];
    internal bool CutsIssuedPeriod { get; set; }
    internal Action? OnIssuedPeriodCheck { get; set; }
    internal bool ShiftStoredSigningDeadline { get; set; }
    internal int Saves { get; private set; }
    internal List<ContractEvent> Events { get; } = [];

    internal static async ValueTask<ContractStoreFixture> FromAsync(ContractFixture fixture) =>
        await fixture.Transactions.TransactLockedAsync(fixture.Id,
            (tx, _) => Task.FromResult<ContractStoreFixture?>(((Transaction)tx).Store), default, saveContract: false)
        ?? throw new InvalidOperationException("The fixture contract store is unavailable.");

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
        internal ContractStoreFixture Store => store;
        public Guid RentalRequestId => id;
        public IRentalTransaction Rental => rental;
        public DateTimeOffset? StoredSigningDeadline => Contract?.Session?.Deadline +
            (store.ShiftStoredSigningDeadline ? TimeSpan.FromHours(1) : TimeSpan.Zero);
        public RentalContract? Contract => store.Contracts.GetValueOrDefault(id);

        public Task<bool> CutsIssuedPeriodAsync(DateOnly end, CancellationToken token)
        {
            store.IssuedPeriodChecks.Add(end);
            store.OnIssuedPeriodCheck?.Invoke();
            return Task.FromResult(store.CutsIssuedPeriod);
        }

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
