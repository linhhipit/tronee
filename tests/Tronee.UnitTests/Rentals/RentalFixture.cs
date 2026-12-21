using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

internal sealed class RentalClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 2, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}

internal sealed class RentalFixture : IRentalRepository
{
    private readonly SemaphoreSlim gate = new(1);

    public RentalFixture()
    {
        Listing = new(Owner, true, true, new(4_000_000m, 1, 6, 5, "Yên tĩnh", new DepositPolicy.ByRentMonths(2)), 3);
        Service = new(this, Clock);
    }

    public Guid Owner { get; } = Guid.NewGuid();
    public Guid Applicant { get; } = Guid.NewGuid();
    public RentalTarget Target { get; } = RentalTarget.Room(Guid.NewGuid());
    public RentalTarget OtherRoom { get; } = RentalTarget.Room(Guid.NewGuid());
    public RentalPeriod Period { get; } = new(new(2027, 1, 1), new(2027, 2, 1));
    public RentalClock Clock { get; } = new();
    public RentalRequestService Service { get; }
    public RentalListing Listing { get; set; }
    public List<RentalPeriod> UnavailablePeriods { get; } = [];
    public Dictionary<Guid, RentalRequest> Requests { get; } = [];
    public Dictionary<Guid, RentalDeposit> Deposits { get; } = [];
    public Dictionary<Guid, Guid> AcceptedTransactions { get; } = [];
    public Dictionary<Guid, GenerateRentalContract> Jobs { get; } = [];
    public Dictionary<Guid, DepositException> Exceptions { get; } = [];
    public Dictionary<Guid, SigningResolution> Resolutions { get; } = [];
    public bool FailContractEnqueue { get; set; }
    public HashSet<Guid> Unresolved { get; } = [];
    public HashSet<Guid> UnresolvedAtDeadline { get; } = [];
    private List<ReconciledDepositTransaction> Transactions { get; } = [];

    public Task<RentalResult> SendAsync(RentalTarget target, RentalPeriod period, Guid? applicant = null) =>
        Service.SubmitAsync(new(applicant ?? Applicant, true), new(target, period, 2));

    public async Task<Guid> SubmitAsync(RentalTarget? target = null, RentalPeriod? period = null, Guid? applicant = null)
    {
        var result = await SendAsync(target ?? Target, period ?? Period, applicant);
        Assert.Equal(RentalOutcome.Submitted, result.Outcome);
        return Assert.IsType<Guid>(result.RentalRequestId);
    }

    public async Task<Guid> AcceptNewAsync()
    {
        var id = await SubmitAsync();
        Assert.Equal(RentalOutcome.Accepted, (await Service.AcceptAsync(id, Owner)).Outcome);
        return id;
    }

    public Guid Pay(Guid id, decimal? amount = null, DateTimeOffset? receivedAt = null, DateTimeOffset? reconciledAt = null)
    {
        var transaction = new ReconciledDepositTransaction(
            Guid.NewGuid(), id, amount ?? Requests[id].Terms.DepositAmount, receivedAt ?? Clock.Now, reconciledAt ?? Clock.Now);
        Transactions.Add(transaction);
        return transaction.Id;
    }

    public async Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try { return Requests.GetValueOrDefault(rentalRequestId)?.Target; }
        finally { gate.Release(); }
    }

    public async Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var requests = Requests.ToArray();
            var deposits = Deposits.ToArray();
            var accepted = AcceptedTransactions.ToArray();
            var jobs = Jobs.ToArray();
            var exceptions = Exceptions.ToArray();
            try { return await operation(new Transaction(this, target)); }
            catch
            {
                Restore(Requests, requests);
                Restore(Deposits, deposits);
                Restore(AcceptedTransactions, accepted);
                Restore(Jobs, jobs);
                Restore(Exceptions, exceptions);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private static void Restore<T>(Dictionary<Guid, T> current, KeyValuePair<Guid, T>[] before)
    {
        current.Clear();
        foreach (var (id, value) in before)
            current.Add(id, value);
    }

    private sealed class Transaction(RentalFixture store, RentalTarget target) : IRentalTransaction
    {
        public Task<RentalListing?> GetListingAsync(
            Guid applicantId, RentalPeriod period, int occupants, CancellationToken cancellationToken) =>
            Task.FromResult<RentalListing?>(store.Listing);

        public Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RentalPeriod>>([
                .. store.UnavailablePeriods,
                .. store.Requests.Values
                    .Where(r => r.Target == target && r.Status == RentalRequestStatus.Accepted)
                    .Select(r => r.Terms.Period)]);

        public Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(store.Requests.GetValueOrDefault(id));

        public Task<IReadOnlyList<RentalRequest>> GetPendingRequestsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RentalRequest>>([
                .. store.Requests.Values.Where(r => r.Target == target && r.Status == RentalRequestStatus.Pending)]);

        public Task SaveRequestAsync(RentalRequest request, CancellationToken cancellationToken)
        {
            store.Requests[request.Id] = request;
            return Task.CompletedTask;
        }

        public Task<RentalDeposit?> GetDepositAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(store.Deposits.GetValueOrDefault(id));

        public Task SaveDepositAsync(RentalDeposit deposit, CancellationToken cancellationToken)
        {
            store.Deposits[deposit.RentalRequestId] = deposit;
            return Task.CompletedTask;
        }

        public Task<SigningResolution> GetSigningResolutionAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(store.Resolutions.GetValueOrDefault(id));

        public Task EnqueueContractOnceAsync(GenerateRentalContract intent, CancellationToken cancellationToken)
        {
            if (store.FailContractEnqueue)
                throw new InvalidOperationException("Hàng đợi mô phỏng chưa sẵn sàng.");
            Assert.True(store.Jobs.TryAdd(intent.RentalRequestId, intent));
            return Task.CompletedTask;
        }

        public Task<DepositReconciliation> ReadDepositReconciliationAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(new DepositReconciliation(store.Unresolved.Contains(id), store.UnresolvedAtDeadline.Contains(id),
                [.. store.Transactions.Where(t => t.RentalRequestId == id)]));

        public Task<Guid?> GetAcceptedTransactionAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(store.AcceptedTransactions.TryGetValue(id, out var transaction) ? (Guid?)transaction : null);

        public Task<bool> TryAcceptTransactionAsync(Guid id, Guid transactionId, CancellationToken cancellationToken) =>
            Task.FromResult(!store.AcceptedTransactions.ContainsValue(transactionId) &&
                store.AcceptedTransactions.TryAdd(id, transactionId));

        public Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken cancellationToken)
        {
            store.Exceptions.TryAdd(exception.TransactionId, exception);
            return Task.CompletedTask;
        }
    }
}
