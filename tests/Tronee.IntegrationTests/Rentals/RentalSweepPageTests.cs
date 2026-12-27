using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed class RentalSweepPageTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";

    [FixtureFact(OptIn)]
    public Task SweepPage_ReachesLaterDeadlineAndRetriesMissingEvidence() => CheckSweepAsync(false);

    [FixtureFact(OptIn)]
    public Task SweepPage_ContinuesAfterRemovedCursorWithEqualDeadlines() => CheckSweepAsync(true);

    [FixtureFact(OptIn)]
    public async Task SweepPage_DefersNewlyDueDepositUntilNextPass()
    {
        var evidence = new Evidence();
        await using var fixture = await StartFixtureAsync(evidence);
        var expiry = await fixture.ServiceAsync<RentalExpiry, RentalExpiry>(Task.FromResult);
        var ids = await SeedAsync(fixture, evidence, equalDeadlines: false);

        // The first 200 are due now. The last deposit is due one minute later.
        fixture.Clock.Now = fixture.Clock.Now.AddHours(24);
        Assert.Equal(0, await expiry.SweepAsync(default));
        Assert.Equal(ids.Take(200), evidence.Reads);

        evidence.Reads.Clear();
        fixture.Clock.Now = fixture.Clock.Now.AddHours(3);
        Assert.Equal(0, await expiry.SweepAsync(default));
        Assert.Empty(evidence.Reads);
        await AssertLastAsync(RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);

        // The next pass retries the original page before reaching the newly due deposit.
        evidence.Missing.Remove(ids[0]);
        Assert.Equal(1, await expiry.SweepAsync(default));
        Assert.Equal(ids.Take(200), evidence.Reads);
        evidence.Reads.Clear();
        Assert.Equal(1, await expiry.SweepAsync(default));
        Assert.Equal([ids[200]], evidence.Reads);
        await AssertLastAsync(RentalRequestStatus.Expired, RentalDepositStatus.Expired);

        evidence.Reads.Clear();
        Assert.Equal(0, await expiry.SweepAsync(default));
        Assert.Equal(ids.Skip(1).Take(199), evidence.Reads);

        async Task AssertLastAsync(RentalRequestStatus request, RentalDepositStatus deposit)
        {
            Assert.Equal(request, await fixture.QueryAsync(db => db.Set<RentalRequestRow>()
                .Where(row => row.Id == ids[200]).Select(row => row.Status).SingleAsync()));
            Assert.Equal(deposit, await fixture.QueryAsync(db => db.Set<RentalDepositRow>()
                .Where(row => row.RentalRequestId == ids[200]).Select(row => row.Status).SingleAsync()));
        }
    }

    private static Task<RentalPostgresFixture> StartFixtureAsync(Evidence evidence) =>
        RentalPostgresFixture.StartAsync(configure: services =>
        {
            // Run ticks manually, even if setup takes longer than the host interval.
            services.Remove(services.Single(service => service.ImplementationType == typeof(RentalExpiryHost)));
            services.AddScoped<PostgresRentalRepository>();
            services.AddScoped<IRentalRepository>(provider =>
                new Repository(provider.GetRequiredService<PostgresRentalRepository>(), evidence));
        });

    private static async Task<Guid[]> SeedAsync(RentalPostgresFixture fixture, Evidence evidence, bool equalDeadlines)
    {
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner, whole: true);
        var ids = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).Order().ToArray();
        evidence.Missing.UnionWith(ids.Take(200));
        await fixture.QueryAsync(db =>
        {
            // Reverse insertion order so equal deadlines require a stable tie-breaker.
            for (var i = 200; i >= 0; i--)
            {
                var created = fixture.Clock.Now.AddMinutes(i == 200 && !equalDeadlines ? 1 : 0);
                var start = fixture.Start.AddMonths(i);
                var terms = new RentalTerms(new(start, start.AddMonths(1)), 2, 9_000_000, 18_000_000, 5, null);
                db.Add(RentalRequestRow.From(new(ids[i], RentalTarget.WholeProperty(place.PropertyId), tenant.Id,
                    owner.Id, terms, null, created, RentalRequestStatus.Accepted)));
                db.Add(new RentalDepositRow
                {
                    RentalRequestId = ids[i],
                    Status = RentalDepositStatus.PendingPayment,
                    CreatedAt = created,
                    UpdatedAt = created,
                    PaymentDeadlineAt = created.AddHours(24)
                });
            }
            return db.SaveChangesAsync();
        });
        return ids;
    }

    private static async Task CheckSweepAsync(bool removeCursor)
    {
        var evidence = new Evidence();
        await using var fixture = await StartFixtureAsync(evidence);
        var expiry = await fixture.ServiceAsync<RentalExpiry, RentalExpiry>(Task.FromResult);
        var ids = await SeedAsync(fixture, evidence, equalDeadlines: removeCursor);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(27);
        Assert.Equal(0, await expiry.SweepAsync(default));
        Assert.Equal(ids.Take(200), removeCursor ? evidence.Reads.AsEnumerable() : evidence.Reads.Order());
        Assert.Equal(201, await CountWaitingAsync());

        if (removeCursor)
            await fixture.QueryAsync(db => db.Set<RentalDepositRow>().Where(row => row.RentalRequestId == ids[199]).ExecuteDeleteAsync());

        evidence.Reads.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => expiry.SweepAsync(new CancellationToken(true)));
        Assert.Equal(1, await expiry.SweepAsync(default));
        Assert.Equal([ids[200]], evidence.Reads);
        Assert.Equal(removeCursor ? 199 : 200, await CountWaitingAsync());
        Assert.Equal(200, await fixture.QueryAsync(db => db.Set<RentalRequestRow>().CountAsync(row => row.Status == RentalRequestStatus.Accepted)));
        await AssertExpiredAsync(ids[200]);

        evidence.Missing.Remove(ids[0]);
        Assert.Equal(1, await expiry.SweepAsync(default));
        await AssertExpiredAsync(ids[0]);
        Assert.Equal(removeCursor ? 198 : 199, await CountWaitingAsync());

        Task<int> CountWaitingAsync() => fixture.QueryAsync(db =>
            db.Set<RentalDepositRow>().CountAsync(row => row.Status == RentalDepositStatus.PendingPayment));

        async Task AssertExpiredAsync(Guid id)
        {
            Assert.True(await fixture.QueryAsync(db => db.Set<RentalRequestRow>().AnyAsync(row =>
                row.Id == id && row.Status == RentalRequestStatus.Expired)));
            Assert.True(await fixture.QueryAsync(db => db.Set<RentalDepositRow>().AnyAsync(row =>
                row.RentalRequestId == id && row.Status == RentalDepositStatus.Expired)));
        }
    }

    private sealed class Evidence
    {
        public HashSet<Guid> Missing { get; } = [];
        public List<Guid> Reads { get; } = [];
    }

    private sealed class Repository(PostgresRentalRepository inner, Evidence evidence) : IRentalRepository
    {
        public Task<RentalTarget?> FindTargetAsync(Guid id, CancellationToken token) => inner.FindTargetAsync(id, token);

        public Task<TResult> ForTargetAsync<TResult>(RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken token) =>
            inner.ForTargetAsync(target, tx => operation(new Transaction(tx, evidence)), token);
    }

    // Only the availability of evidence changes. Locks, reads, writes and commits use PostgreSQL.
    private sealed class Transaction(IRentalTransaction inner, Evidence evidence) : IRentalTransaction
    {
        public Task<DepositReconciliation?> ReadDepositReconciliationAsync(Guid id, CancellationToken token)
        {
            evidence.Reads.Add(id);
            return evidence.Missing.Contains(id)
                ? Task.FromResult<DepositReconciliation?>(null)
                : inner.ReadDepositReconciliationAsync(id, token);
        }

        public Task AcquireTargetAsync(RentalTarget target, CancellationToken token) =>
            inner.AcquireTargetAsync(target, token);

        public Task LockRequestAsync(Guid rentalRequestId, CancellationToken token) =>
            inner.LockRequestAsync(rentalRequestId, token);

        public Task LockDepositCreationAsync(Guid rentalRequestId, CancellationToken token) =>
            throw new InvalidOperationException("A sweep must never acquire the deposit creation lock.");

        public Task<bool> HasWorkspaceAccessAsync(Guid actorId, RentalWorkspace workspace, CancellationToken token) =>
            inner.HasWorkspaceAccessAsync(actorId, workspace, token);

        public Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken token) =>
            inner.HasHandoverConflictAsync(period, token);

        public Task StageDepositPaymentOpeningOnceAsync(RentalDeposit deposit, decimal amount, CancellationToken token) =>
            inner.StageDepositPaymentOpeningOnceAsync(deposit, amount, token);

        public Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken token) =>
            inner.StageNotificationOnceAsync(notice, token);

        public Task<RentalListing?> GetListingAsync(Guid applicantId, RentalPeriod period, int occupants, CancellationToken token) =>
            inner.GetListingAsync(applicantId, period, occupants, token);

        public Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken token) =>
            inner.GetUnavailablePeriodsAsync(token);

        public Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken token) =>
            inner.GetRequestAsync(id, token);

        public Task<IReadOnlyList<RentalRequest>> GetOpenRequestsAsync(Guid applicantId, CancellationToken token) =>
            inner.GetOpenRequestsAsync(applicantId, token);

        public Task<IReadOnlyList<RentalRequest>> GetPendingRequestsAsync(CancellationToken token) =>
            inner.GetPendingRequestsAsync(token);

        public Task SaveRequestAsync(RentalRequest request, CancellationToken token) =>
            inner.SaveRequestAsync(request, token);

        public Task<RentalDeposit?> GetDepositAsync(Guid rentalRequestId, CancellationToken token) =>
            inner.GetDepositAsync(rentalRequestId, token);

        public Task SaveDepositAsync(RentalDeposit deposit, CancellationToken token) =>
            inner.SaveDepositAsync(deposit, token);

        public Task<SigningResolution> GetSigningResolutionAsync(Guid rentalRequestId, CancellationToken token) =>
            inner.GetSigningResolutionAsync(rentalRequestId, token);

        public Task EnqueueContractOnceAsync(GenerateRentalContract intent, CancellationToken token) =>
            inner.EnqueueContractOnceAsync(intent, token);

        public Task<bool> TryAcceptTransactionAsync(Guid rentalRequestId, Guid transactionId, CancellationToken token) =>
            inner.TryAcceptTransactionAsync(rentalRequestId, transactionId, token);

        public Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken token) =>
            inner.RecordDepositExceptionOnceAsync(exception, token);
    }
}
