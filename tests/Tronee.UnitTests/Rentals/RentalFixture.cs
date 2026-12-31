using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<RentalTarget, SemaphoreSlim> targetLocks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> requestLocks = new();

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
    public ConcurrentDictionary<Guid, RentalRequest> Requests { get; } = new();
    public Dictionary<Guid, RentalDeposit> Deposits { get; } = [];
    public Dictionary<Guid, Guid> AcceptedTransactions { get; } = [];
    public Dictionary<Guid, GenerateRentalContract> Jobs { get; } = [];
    public Dictionary<Guid, DepositException> Exceptions { get; } = [];
    public Dictionary<Guid, SigningResolution> Resolutions { get; } = [];
    public List<(string Scope, Guid Id)> LockOperations { get; } = [];
    public Guid PriorHandoverRequestId { get; } = Guid.NewGuid();
    public Action<Guid>? OnDepositCreationLock { get; set; }
    public Func<Task>? PauseNextTargetLock { get; set; }
    public Action<Guid, RentalWorkspace>? OnWorkspaceAccess { get; set; }
    public HashSet<Guid> RevokedActors { get; } = [];
    public Dictionary<(RentalNotificationKey, Guid), RentalNotification> Notices { get; } = [];
    public RentalNotificationEvent? FailNotification { get; set; }
    public HashSet<Guid> PaymentOpenings { get; } = [];
    public List<RentalPeriod> HandoverConflicts { get; } = [];
    public Func<RentalTarget, RentalPeriod, bool>? ReadContractHandoverConflict { get; set; }
    public bool FailContractEnqueue { get; set; }
    public HashSet<Guid> Unresolved { get; } = [];
    public HashSet<Guid> UnresolvedAtDeadline { get; } = [];
    public Func<Guid, DepositReconciliation?>? ReadEvidence { get; set; }
    public List<ReconciledDepositTransaction> Transactions { get; } = [];

    public Task<RentalResult> SendAsync(RentalTarget target, RentalPeriod period, Guid? applicant = null) =>
        Service.SubmitAsync(new(applicant ?? Applicant, true), new(target, Seen(period)));

    // What the form shows for the current offer. A choice without valid terms still sends some numbers.
    public RentalTerms Seen(RentalPeriod period, int occupants = 2) =>
        RentalRequestService.Snapshot(period, occupants, Listing.Offer, Listing.MaxOccupants, DateOnly.MinValue) ??
        new(period, occupants, 1m, 1m, 1, null);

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

    public Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
        Task.FromResult(Requests.GetValueOrDefault(rentalRequestId)?.Target);

    public Task<bool> BlockForHandoverAsync(Guid id) => ForTargetAsync(Requests[id].Target, async tx =>
    {
        await tx.AcquireTargetAsync(Requests[id].Target, default);
        await tx.LockRequestAsync(PriorHandoverRequestId, default);
        HandoverConflicts.Add(new(Period.Start, DateOnly.MaxValue));
        return true;
    }, default);

    public async Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        using var tx = new Transaction(this, target);
        try { return await operation(tx); }
        catch
        {
            tx.RollBack();
            throw;
        }
    }

    private static void Restore<TKey, T>(IDictionary<TKey, T> current, KeyValuePair<TKey, T>[] before) where TKey : notnull
    {
        current.Clear();
        foreach (var (id, value) in before)
            current.Add(id, value);
    }

    private sealed class Transaction(RentalFixture store, RentalTarget target) : IRentalTransaction, IDisposable
    {
        private SemaphoreSlim? heldLock;
        private readonly Dictionary<Guid, SemaphoreSlim> heldRequests = [];
        private Action? rollback;

        public async Task AcquireTargetAsync(RentalTarget requested, CancellationToken token)
        {
            Assert.Equal(target, requested);
            Assert.Null(heldLock);
            var gate = store.targetLocks.GetOrAdd(target, _ => new SemaphoreSlim(1));
            await gate.WaitAsync(token);
            heldLock = gate;
            store.LockOperations.Add(("target", requested.Id));
            var requests = store.Requests.ToArray();
            var deposits = store.Deposits.ToArray();
            var accepted = store.AcceptedTransactions.ToArray();
            var jobs = store.Jobs.ToArray();
            var exceptions = store.Exceptions.ToArray();
            var notices = store.Notices.ToArray();
            var openings = store.PaymentOpenings.ToArray();
            rollback = () =>
            {
                Restore(store.Requests, requests);
                Restore(store.Deposits, deposits);
                Restore(store.AcceptedTransactions, accepted);
                Restore(store.Jobs, jobs);
                Restore(store.Exceptions, exceptions);
                Restore(store.Notices, notices);
                store.PaymentOpenings.Clear();
                store.PaymentOpenings.UnionWith(openings);
            };
            var pause = store.PauseNextTargetLock;
            store.PauseNextTargetLock = null;
            if (pause is not null)
                await pause();
        }

        public async Task LockRequestAsync(Guid id, CancellationToken token)
        {
            Assert.NotNull(heldLock);
            var gate = store.requestLocks.GetOrAdd(id, _ => new SemaphoreSlim(1));
            await gate.WaitAsync(token);
            heldRequests.Add(id, gate);
            store.LockOperations.Add(("request", id));
        }

        public Task LockDepositCreationAsync(Guid id, CancellationToken token)
        {
            Assert.Contains(id, heldRequests.Keys);
            Assert.Equal(RentalRequestStatus.Pending, store.Requests[id].Status);
            store.OnDepositCreationLock?.Invoke(id);
            return Task.CompletedTask;
        }

        public void RollBack() => rollback?.Invoke();
        public void Dispose()
        {
            foreach (var gate in heldRequests.Values.Reverse())
                gate.Release();
            heldLock?.Release();
        }

        public Task<bool> HasWorkspaceAccessAsync(Guid actorId, RentalWorkspace workspace, CancellationToken token)
        {
            store.OnWorkspaceAccess?.Invoke(actorId, workspace);
            return Task.FromResult(!store.RevokedActors.Contains(actorId));
        }

        public Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken token)
        {
            Assert.NotNull(heldLock);
            return Task.FromResult(store.HandoverConflicts.Any(period.Overlaps) ||
                store.ReadContractHandoverConflict?.Invoke(target, period) == true);
        }

        public Task StageDepositPaymentOpeningOnceAsync(RentalDeposit deposit, decimal amount, CancellationToken token)
        {
            Assert.Equal(store.Requests[deposit.RentalRequestId].Terms.DepositAmount, amount);
            store.PaymentOpenings.Add(deposit.RentalRequestId);
            return Task.CompletedTask;
        }

        public Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken token)
        {
            if (notice.SourceKey.Event == store.FailNotification)
                throw new InvalidOperationException("Hàng đợi thông báo mô phỏng chưa sẵn sàng.");
            store.Notices.TryAdd((notice.SourceKey, notice.RecipientAccountId), notice);
            return Task.CompletedTask;
        }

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

        public Task<IReadOnlyList<RentalRequest>> GetOpenRequestsAsync(Guid applicantId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RentalRequest>>([
                .. store.Requests.Values.Where(r => r.Target == target && r.ApplicantUserId == applicantId &&
                    r.Status is RentalRequestStatus.Pending or RentalRequestStatus.Accepted)]);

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

        public Task<DepositReconciliation?> ReadDepositReconciliationAsync(Guid id, CancellationToken cancellationToken)
        {
            Assert.Contains(id, heldRequests.Keys);
            if (store.ReadEvidence is { } read)
                return Task.FromResult(read(id));

            return Task.FromResult<DepositReconciliation?>(new DepositSnapshot(id,
                store.AcceptedTransactions.TryGetValue(id, out var transaction) ? transaction : null,
                store.Unresolved.Contains(id), store.UnresolvedAtDeadline.Contains(id),
                [.. store.Transactions.Where(t => t.RentalRequestId == id)]));
        }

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
