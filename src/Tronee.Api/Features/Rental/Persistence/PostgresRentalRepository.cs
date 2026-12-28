using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental.Persistence;

internal sealed class PostgresRentalRepository(TroneeDbContext db, RentalPlaces places,
    BusinessNotificationPublisher notifications, KycOptions kyc, TimeProvider clock,
    IDepositPaymentSignals signals) : IRentalRepository
{
    public async Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
        (await db.Set<RentalRequestRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == rentalRequestId, cancellationToken))
            ?.Target();

    public async Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await operation(new Transaction(db, places, notifications, kyc, clock, signals, target));
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // READ COMMITTED: each read after the locks sees what the previous lock holder committed.
    private sealed class Transaction(TroneeDbContext db, RentalPlaces places, BusinessNotificationPublisher notifications,
        KycOptions kyc, TimeProvider clock, IDepositPaymentSignals signals, RentalTarget target) : IRentalTransaction, IClosedDepositSweep
    {
        // TryAcceptTransactionAsync and saving Held/Settled are disabled in this repository.
        // Remove this capability before enabling either operation.
        public bool IsIntakeClosed => signals is DepositPaymentSignals adapter && adapter.IsClosedFor(db);

        public async Task<(RentalDeposit? Deposit, bool HasContract)> LockDepositAsync(Guid id, CancellationToken token)
        {
            if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
                throw new InvalidOperationException("A deposit decision requires a read committed transaction.");

            // After the target and request advisory lock, block concurrent contract FK inserts.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM "RentalRequests" WHERE "Id" = {id} FOR UPDATE""", token);
            var deposit = await db.Set<RentalDepositRow>()
                .FromSql($"""SELECT * FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""")
                .AsNoTracking().SingleOrDefaultAsync(token);
            // Pending signing resolution is ambiguous. Any existing contract vetoes release.
            var hasContract = await db.Set<RentalContractRow>().AnyAsync(row => row.RentalRequestId == id, token);
            return (deposit?.ToDomain(), hasContract);
        }

        private bool? targetLocked;

        // Landlord changes to publication, prices and policy lock the property row FOR UPDATE.
        // A shared lock on it waits for them and still lets other rooms of the property proceed.
        public async Task AcquireTargetAsync(RentalTarget requested, CancellationToken cancellationToken)
        {
            if (requested != target)
                throw new ArgumentException("The transaction is scoped to another rental target.", nameof(requested));

            cancellationToken.ThrowIfCancellationRequested();
            // Re-entrant callers must not start a new lock sequence after taking the request lock.
            targetLocked ??= target.RoomId is { } roomId
                ? await LockRoomAsync(roomId, cancellationToken)
                : await db.Database.SqlQuery<Guid?>($"""
                    SELECT "Id" AS "Value" FROM "RentalProperties" WHERE "Id" = {target.Id} FOR NO KEY UPDATE
                    """).SingleOrDefaultAsync(cancellationToken) is not null;
        }

        private async Task<bool> LockRoomAsync(Guid roomId, CancellationToken token)
        {
            const string savepoint = "rental_target";
            const int maxAttempts = 3;
            var transaction = db.Database.CurrentTransaction!;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                await transaction.CreateSavepointAsync(savepoint, token);
                var propertyId = await db.Database.SqlQuery<Guid?>($"""
                    SELECT "Id" AS "Value" FROM "RentalProperties"
                    WHERE "Id" = (SELECT "RentalPropertyId" FROM "Rooms" WHERE "Id" = {roomId}) FOR SHARE
                    """).SingleOrDefaultAsync(token);
                var currentId = await db.Database.SqlQuery<Guid?>($"""
                    SELECT "RentalPropertyId" AS "Value" FROM "Rooms" WHERE "Id" = {roomId} FOR NO KEY UPDATE
                    """).SingleOrDefaultAsync(token);

                // A move may have committed while we waited for the room. Never wait for
                // the new property with the room locked. Retry only the lock sequence.
                var matched = currentId is not null && currentId == propertyId;
                if (!matched)
                    await transaction.RollbackToSavepointAsync(savepoint, token);
                await transaction.ReleaseSavepointAsync(savepoint, token);
                if (matched || currentId is null)
                    return matched;
            }

            // Persistent churn follows the same unavailable path as a missing target.
            return false;
        }

        public Task LockRequestAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            targetLocked == false ? Task.CompletedTask : db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"rental-request:{rentalRequestId:N}"}, 0))", cancellationToken);

        private Guid? lockedDepositId;

        public async Task LockDepositCreationAsync(Guid rentalRequestId, CancellationToken cancellationToken)
        {
            if (lockedDepositId == rentalRequestId)
                return;

            // Match PaymentStore.LockObligationsAsync even when the deposit row does not exist yet.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"payment-deposit:{rentalRequestId:N}"}, 0))", cancellationToken);
            lockedDepositId = rentalRequestId;
        }

        public Task<bool> HasWorkspaceAccessAsync(Guid actorId, RentalWorkspace workspace, CancellationToken cancellationToken) =>
            db.Set<AuthUser>().AnyAsync(user => user.Id == actorId && user.VerifiedAt != null &&
                (user.Role == AuthRoles.Landlord || workspace == RentalWorkspace.Tenant && user.Role == AuthRoles.Tenant),
                cancellationToken);

        // A later start is still accepted, because the earlier tenant may hand the place over before that day.
        public async Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken cancellationToken)
        {
            var today = VietnamCalendar.Today(clock.GetUtcNow());
            return period.Start <= today && await RentalHolds.NotReturned(Holds(), today).AnyAsync(cancellationToken);
        }

        public Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken cancellationToken) =>
            notifications.PublishAsync(notice, cancellationToken);

        public async Task<RentalListing?> GetListingAsync(
            Guid applicantId, RentalPeriod period, int occupants, CancellationToken cancellationToken)
        {
            if (targetLocked == false || await places.FindAsync(target, cancellationToken) is not { } place)
                return null;

            // The other required contract fields are NOT NULL on the request. A name stays usable after the
            // document expires, because only sending a request needs a current KYC result.
            var owner = place.Property.OwnerUserId;
            var provider = kyc.ActiveProvider;
            var names = provider is null ? 0 : await db.Set<UserIdentityRow>().CountAsync(row =>
                (row.UserId == owner || row.UserId == applicantId) && row.Provider == provider && row.RevokedAt == null,
                cancellationToken);
            return new(owner, place.AcceptsRequests, names == 2, place.OfferFor(occupants), place.MaxOccupants);
        }

        public async Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken cancellationToken) =>
            [.. (await Holds().ToListAsync(cancellationToken)).Select(hold => new RentalPeriod(hold.Start, hold.End))];

        public async Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken cancellationToken) =>
            (await ReadAsync(row => row.Id == id, cancellationToken)).SingleOrDefault();

        public Task<IReadOnlyList<RentalRequest>> GetOpenRequestsAsync(Guid applicantId, CancellationToken cancellationToken) =>
            ReadAsync(row => row.ApplicantUserId == applicantId &&
                (row.Status == RentalRequestStatus.Pending || row.Status == RentalRequestStatus.Accepted), cancellationToken);

        public Task<IReadOnlyList<RentalRequest>> GetPendingRequestsAsync(CancellationToken cancellationToken) =>
            ReadAsync(row => row.Status == RentalRequestStatus.Pending, cancellationToken);

        public async Task SaveRequestAsync(RentalRequest request, CancellationToken cancellationToken)
        {
            var updated = await db.Set<RentalRequestRow>().Where(row => row.Id == request.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, request.Status)
                    .SetProperty(row => row.RejectedReason, request.RejectedReason)
                    .SetProperty(row => row.UpdatedAt, request.UpdatedAt), cancellationToken);
            if (updated == 0)
                await InsertAsync(RentalRequestRow.From(request), cancellationToken);
        }

        public async Task<RentalDeposit?> GetDepositAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            (await db.Set<RentalDepositRow>().AsNoTracking()
                .SingleOrDefaultAsync(row => row.RentalRequestId == rentalRequestId, cancellationToken))?.ToDomain();

        public async Task SaveDepositAsync(RentalDeposit deposit, CancellationToken cancellationToken)
        {
            if (deposit.Status is RentalDepositStatus.Held or RentalDepositStatus.Settled)
                throw DepositPaymentsAreClosed();

            var updated = await db.Set<RentalDepositRow>().Where(row => row.RentalRequestId == deposit.RentalRequestId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, deposit.Status)
                    .SetProperty(row => row.UpdatedAt, deposit.UpdatedAt), cancellationToken);
            if (updated == 0)
            {
                await LockDepositCreationAsync(deposit.RentalRequestId, cancellationToken);
                await InsertAsync(new RentalDepositRow
                {
                    RentalRequestId = deposit.RentalRequestId,
                    PaymentDeadlineAt = deposit.PaymentDeadlineAt,
                    Status = deposit.Status,
                    CreatedAt = deposit.CreatedAt,
                    UpdatedAt = deposit.UpdatedAt
                }, cancellationToken);
            }
        }

        public async Task<DepositReconciliation?> ReadDepositReconciliationAsync(Guid rentalRequestId, CancellationToken cancellationToken)
        {
            // Keep the deposit locked through the rental decision. Signals can veto the empty snapshot,
            // but cannot reconstruct the payment history at the deadline.
            if (await signals.HasSignalAsync(rentalRequestId, cancellationToken))
                return new ClosedIntakePendingReview(rentalRequestId);

            // Closed intake only. Replace this stub before enabling collection. NoEvidence cannot prove nonpayment.
            return new DepositSnapshot(rentalRequestId, null, false, false, []);
        }

        public Task<SigningResolution> GetSigningResolutionAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            ContractPersistence.ReadResolutionAsync(db, rentalRequestId, cancellationToken);

        public Task<bool> TryAcceptTransactionAsync(Guid rentalRequestId, Guid transactionId, CancellationToken cancellationToken) =>
            throw DepositPaymentsAreClosed();

        public Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken cancellationToken) =>
            throw DepositPaymentsAreClosed();

        public Task StageDepositPaymentOpeningOnceAsync(RentalDeposit deposit, decimal amount, CancellationToken cancellationToken) =>
            throw DepositPaymentsAreClosed();

        public Task EnqueueContractOnceAsync(GenerateRentalContract intent, CancellationToken cancellationToken) =>
            throw DepositPaymentsAreClosed();

        private static NotSupportedException DepositPaymentsAreClosed() => new("Deposit payments are not open.");

        private IQueryable<RentalHold> Holds()
        {
            var (roomId, propertyId) = (target.RoomId, target.RentalPropertyId);
            return RentalHolds.Committed(db).Where(hold => hold.RoomId == roomId && hold.RentalPropertyId == propertyId);
        }

        private async Task<IReadOnlyList<RentalRequest>> ReadAsync(
            Expression<Func<RentalRequestRow, bool>> filter, CancellationToken cancellationToken)
        {
            if (targetLocked == false)
                return [];

            var (roomId, propertyId) = (target.RoomId, target.RentalPropertyId);
            var rows = await db.Set<RentalRequestRow>().AsNoTracking()
                .Where(row => row.RoomId == roomId && row.RentalPropertyId == propertyId).Where(filter)
                .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToListAsync(cancellationToken);
            if (rows.Count == 0)
                return [];

            var maxOccupants = await db.Set<RoomRow>().Where(room => room.Id == roomId)
                .Select(room => (int?)room.MaxOccupants).SingleOrDefaultAsync(cancellationToken);
            var ownerId = await db.Set<PropertyRow>()
                .Where(property => property.Id == propertyId ||
                    db.Set<RoomRow>().Any(room => room.Id == roomId && room.RentalPropertyId == property.Id))
                .Select(property => property.OwnerUserId).SingleAsync(cancellationToken);
            return [.. rows.Select(row => row.ToDomain(ownerId, maxOccupants))];
        }

        private async Task InsertAsync(object row, CancellationToken cancellationToken)
        {
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            db.Entry(row).State = EntityState.Detached;
        }
    }
}
