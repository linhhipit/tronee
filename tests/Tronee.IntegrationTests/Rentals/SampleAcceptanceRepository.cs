using Tronee.Api.Features.Payments.Persistence;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

internal sealed class SampleAcceptanceRepository(
    IRentalRepository inner, TroneeDbContext db, Guid rentalId, Guid transactionId,
    Func<CancellationToken, Task<ReconciledDepositTransaction?>> read,
    Func<IRentalTransaction, GenerateRentalContract, CancellationToken, Task> generate) : IRentalRepository
{
    public Task<RentalTarget?> FindTargetAsync(Guid id, CancellationToken token) =>
        id == rentalId && id != Guid.Empty ? inner.FindTargetAsync(id, token) : Task.FromResult<RentalTarget?>(null);

    public Task<TResult> ForTargetAsync<TResult>(
        RentalTarget target, Func<IRentalTransaction, Task<TResult>> operation, CancellationToken token) =>
        inner.ForTargetAsync(target, async tx =>
        {
            var sample = new Transaction(tx, db, target, rentalId, transactionId, read, generate);
            var result = await operation(sample);
            sample.CheckComplete();
            return result;
        }, token);

    private sealed class Transaction(
        IRentalTransaction tx, TroneeDbContext db, RentalTarget target, Guid rentalId, Guid transactionId,
        Func<CancellationToken, Task<ReconciledDepositTransaction?>> read,
        Func<IRentalTransaction, GenerateRentalContract, CancellationToken, Task> generate)
        : IRentalTransaction, IDepositDecisionLock
    {
        private enum Step { Start, Target, Request, Locked, Read, Ready, Linked, Held, Generated, Notified }
        private Step step;
        private RentalDeposit? locked;
        private Guid receiptId;
        private DateTimeOffset heldAt;
        private RentalNotification? expectedNotice;

        private static void Require(bool condition)
        {
            if (!condition)
                throw new InvalidOperationException("Unexpected sample deposit operation.");
        }

        public void CheckComplete() => Require(step is not (Step.Linked or Step.Held or Step.Generated));

        public async Task AcquireTargetAsync(RentalTarget requested, CancellationToken token)
        {
            Require(step == Step.Start && requested == target && db.Database.CurrentTransaction is not null);
            await tx.AcquireTargetAsync(requested, token);
            step = Step.Target;
        }

        public async Task LockRequestAsync(Guid id, CancellationToken token)
        {
            Require(step == Step.Target && id == rentalId && id != Guid.Empty);
            await tx.LockRequestAsync(id, token);
            step = Step.Request;
        }

        public async Task<(RentalDeposit? Deposit, bool HasContract)> LockDepositAsync(Guid id, CancellationToken token)
        {
            Require(step == Step.Request && id == rentalId);
            await new PaymentStore(db).LockClassifiedHistoryAsync(transactionId, token);
            var decision = await ((IDepositDecisionLock)tx).LockDepositAsync(id, token);
            locked = decision.Deposit;
            step = Step.Locked;
            return decision;
        }

        public async Task<DepositReconciliation?> ReadDepositReconciliationAsync(Guid id, CancellationToken token)
        {
            if (step != Step.Locked || id != rentalId || locked?.RentalRequestId != id)
                return null;

            step = Step.Read;
            if (await read(token) is not { } receipt || receipt.RentalRequestId != id || receipt.Id != transactionId || receipt.Id == Guid.Empty)
                return null;

            // Both unique keys must identify the same row on replay.
            var links = await db.Database.SqlQuery<bool>($"""
                SELECT ("RentalRequestId" = {id} AND "TransactionId" = {receipt.Id}) AS "Value"
                FROM "SampleAccepted" WHERE "RentalRequestId" = {id} OR "TransactionId" = {receipt.Id}
                """).ToListAsync(token);
            if (links is [true] && locked.Status == RentalDepositStatus.Held)
                return new DepositSnapshot(id, receipt.Id, false, false, [receipt]);
            if (links.Count != 0 || locked.Status != RentalDepositStatus.PendingPayment)
                return null;

            receiptId = receipt.Id;
            step = Step.Ready;
            return new DepositSnapshot(id, null, false, false, [receipt]);
        }

        public async Task<bool> TryAcceptTransactionAsync(Guid id, Guid transactionId, CancellationToken token)
        {
            Require(step == Step.Ready && id == rentalId && transactionId == receiptId);
            Require(await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "SampleAccepted" ("RentalRequestId", "TransactionId") VALUES ({id}, {transactionId})
                """, token) == 1);
            step = Step.Linked;
            return true;
        }

        public async Task SaveDepositAsync(RentalDeposit deposit, CancellationToken token)
        {
            Require(step == Step.Linked && deposit == locked!.Transition(RentalDepositStatus.Held, deposit.UpdatedAt));
            var count = await db.Set<RentalDepositRow>()
                .Where(row => row.RentalRequestId == rentalId && row.Status == RentalDepositStatus.PendingPayment)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalDepositStatus.Held)
                    .SetProperty(row => row.UpdatedAt, deposit.UpdatedAt), token);
            Require(count == 1);
            heldAt = deposit.UpdatedAt;
            step = Step.Held;
        }

        public async Task EnqueueContractOnceAsync(GenerateRentalContract intent, CancellationToken token)
        {
            Require(step == Step.Held && intent.RentalRequestId == rentalId && intent.Target == target);
            var request = await tx.GetRequestAsync(rentalId, token);
            var held = await tx.GetDepositAsync(rentalId, token);
            Require(request is not null && held is not null && GenerateRentalContract.FromHeld(request, held) == intent);
            expectedNotice = new(new(rentalId, RentalNotificationEvent.DepositHeld), RentalNotificationKind.DepositReconciled,
                intent.ApplicantUserId, RentalWorkspace.Tenant, heldAt);
            await generate(tx, intent, token);
            step = Step.Generated;
        }

        public async Task StageNotificationOnceAsync(RentalNotification notice, CancellationToken token)
        {
            Require(step == Step.Generated && notice == expectedNotice);
            await tx.StageNotificationOnceAsync(notice, token);
            step = Step.Notified;
        }

        public Task<RentalRequest?> GetRequestAsync(Guid id, CancellationToken token) => tx.GetRequestAsync(id, token);
        public Task<RentalDeposit?> GetDepositAsync(Guid id, CancellationToken token) => tx.GetDepositAsync(id, token);
        public Task LockDepositCreationAsync(Guid id, CancellationToken token) => tx.LockDepositCreationAsync(id, token);
        public Task<bool> HasWorkspaceAccessAsync(Guid actor, RentalWorkspace workspace, CancellationToken token) =>
            tx.HasWorkspaceAccessAsync(actor, workspace, token);
        public Task<bool> HasHandoverConflictAsync(RentalPeriod period, CancellationToken token) =>
            tx.HasHandoverConflictAsync(period, token);
        public Task<RentalListing?> GetListingAsync(Guid applicant, RentalPeriod period, int occupants, CancellationToken token) =>
            tx.GetListingAsync(applicant, period, occupants, token);
        public Task<IReadOnlyList<RentalPeriod>> GetUnavailablePeriodsAsync(CancellationToken token) =>
            tx.GetUnavailablePeriodsAsync(token);
        public Task<IReadOnlyList<RentalRequest>> GetOpenRequestsAsync(Guid applicant, CancellationToken token) =>
            tx.GetOpenRequestsAsync(applicant, token);
        public Task<IReadOnlyList<RentalRequest>> GetPendingRequestsAsync(CancellationToken token) =>
            tx.GetPendingRequestsAsync(token);
        public Task<SigningResolution> GetSigningResolutionAsync(Guid id, CancellationToken token) =>
            tx.GetSigningResolutionAsync(id, token);

        public Task SaveRequestAsync(RentalRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task RecordDepositExceptionOnceAsync(DepositException exception, CancellationToken token) =>
            throw new NotSupportedException();
        public Task StageDepositPaymentOpeningOnceAsync(RentalDeposit deposit, decimal amount, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
