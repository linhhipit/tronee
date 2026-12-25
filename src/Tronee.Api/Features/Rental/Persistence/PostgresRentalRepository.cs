using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental.Persistence;

internal sealed class PostgresRentalRepository(TroneeDbContext db, RentalPlaces places,
    BusinessNotificationPublisher notifications, KycOptions kyc, TimeProvider clock) : IRentalRepository
{
    public async Task<RentalTarget?> FindTargetAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
        (await db.Set<RentalRequestRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == rentalRequestId, cancellationToken))
            ?.Target();

    public async Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await operation(new Transaction(db, places, notifications, kyc, clock, target));
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // READ COMMITTED: each read after the locks sees what the previous lock holder committed.
    private sealed class Transaction(TroneeDbContext db, RentalPlaces places, BusinessNotificationPublisher notifications,
        KycOptions kyc, TimeProvider clock, RentalTarget target) : IRentalTransaction
    {
        // Landlord changes to publication, prices and policy lock the property row FOR UPDATE.
        // A shared lock on it waits for them and still lets other rooms of the property proceed.
        public async Task AcquireTargetAsync(RentalTarget requested, CancellationToken cancellationToken)
        {
            if (requested != target)
                throw new ArgumentException("The transaction is scoped to another rental target.", nameof(requested));

            if (target.RoomId is { } roomId)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM "RentalProperties"
                    WHERE "Id" = (SELECT "RentalPropertyId" FROM "Rooms" WHERE "Id" = {roomId}) FOR SHARE
                    """, cancellationToken);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""SELECT 1 FROM "Rooms" WHERE "Id" = {roomId} FOR NO KEY UPDATE""", cancellationToken);
                return;
            }

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM "RentalProperties" WHERE "Id" = {target.Id} FOR NO KEY UPDATE""", cancellationToken);
        }

        public Task LockRequestAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"rental-request:{rentalRequestId:N}"}, 0))", cancellationToken);

        public Task<bool> HasWorkspaceAccessAsync(Guid actorId, RentalWorkspace workspace, CancellationToken cancellationToken) =>
            db.Set<AuthUser>().AnyAsync(user => user.Id == actorId && user.VerifiedAt != null &&
                (user.Role == AuthRoles.Landlord || workspace == RentalWorkspace.Tenant && user.Role == AuthRoles.Tenant),
                cancellationToken);

        // A later start is still accepted, because the earlier tenant may hand the place over before that day.
        public async Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken cancellationToken)
        {
            var today = VietnamCalendar.Today(clock.GetUtcNow());
            return period.Start <= today && (await ReadSignedAsync(cancellationToken)).Any(contract =>
                !IsHandedOver(contract.Status) && contract.EndDate <= today);
        }

        public Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken cancellationToken) =>
            notifications.PublishAsync(notice, cancellationToken);

        public async Task<RentalListing?> GetListingAsync(
            Guid applicantId, RentalPeriod period, int occupants, CancellationToken cancellationToken)
        {
            if (await places.FindAsync(target, cancellationToken) is not { } place)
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

        // A fully signed contract replaces the period of its request, and frees the place once it is handed over.
        public async Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken cancellationToken)
        {
            var signed = (await ReadSignedAsync(cancellationToken)).ToDictionary(contract => contract.RentalRequestId);
            var periods = new List<RentalPeriod>();
            foreach (var held in await ReadAsync(row => row.Status == RentalRequestStatus.Accepted, cancellationToken))
            {
                if (!signed.TryGetValue(held.Id, out var contract))
                    periods.Add(held.Terms.Period);
                else if (!IsHandedOver(contract.Status))
                    periods.Add(new(contract.StartDate, contract.EndDate));
            }

            return periods;
        }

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
                await InsertAsync(new RentalDepositRow
                {
                    RentalRequestId = deposit.RentalRequestId,
                    PaymentDeadlineAt = deposit.PaymentDeadlineAt,
                    Status = deposit.Status,
                    CreatedAt = deposit.CreatedAt,
                    UpdatedAt = deposit.UpdatedAt
                }, cancellationToken);
        }

        // Tronee takes no deposit payment yet. Reconciliation therefore always finds no transaction,
        // and every operation that needs money or a contract fails instead of pretending to succeed.
        public Task<DepositReconciliation> ReadDepositReconciliationAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            Task.FromResult(new DepositReconciliation(false, false, []));

        public Task<Guid?> GetAcceptedTransactionAsync(Guid rentalRequestId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);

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

        private Task<List<RentalContractRow>> ReadSignedAsync(CancellationToken cancellationToken)
        {
            var (roomId, propertyId) = (target.RoomId, target.RentalPropertyId);
            return (from contract in db.Set<RentalContractRow>().AsNoTracking()
                    join request in db.Set<RentalRequestRow>() on contract.RentalRequestId equals request.Id
                    where request.RoomId == roomId && request.RentalPropertyId == propertyId &&
                        contract.Status != RentalContractStatus.Preparing &&
                        contract.Status != RentalContractStatus.PendingSignatures &&
                        contract.Status != RentalContractStatus.SigningExpired
                    select contract).ToListAsync(cancellationToken);
        }

        private static bool IsHandedOver(RentalContractStatus status) =>
            status is RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed;

        private async Task<IReadOnlyList<RentalRequest>> ReadAsync(
            Expression<Func<RentalRequestRow, bool>> filter, CancellationToken cancellationToken)
        {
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
