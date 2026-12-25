using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

/// <summary>
/// Reads and writes contracts on the open transaction of the rental repository, which commits or rolls back everything.
/// The locks on the place and the request, taken by the caller, serialize all writers of one contract.
/// </summary>
internal sealed class PostgresContractStore(TroneeDbContext db, BusinessNotificationPublisher notifications, TimeProvider clock)
    : IContractStore
{
    public async Task<IContractTransaction> LoadAsync(IRentalTransaction rental, Guid rentalRequestId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A contract is loaded inside the transaction of its rental request.");

        var row = await db.Set<RentalContractRow>().AsNoTracking()
            .SingleOrDefaultAsync(contract => contract.RentalRequestId == rentalRequestId, cancellationToken);
        if (row is null)
            return new Transaction(db, notifications, clock, rental, null, null, null);

        var request = await rental.GetRequestAsync(rentalRequestId, cancellationToken)
            ?? throw new InvalidOperationException("The contract must belong to a rental request of this place.");
        var stored = await ContractPersistence.Sessions(db, rentalRequestId).SingleOrDefaultAsync(cancellationToken);
        var session = stored is null ? null : await RestoreAsync(stored, cancellationToken);
        var source = HeldRentalRequest.From(request);
        var contract = RentalContract.Restore(source, row.PrimaryTenantUserId,
            new(row.StartDate, row.EndDate, row.MonthlyRent, row.PaymentDay, row.OccupantCount, source.Terms.Rules),
            row.Status, row.DocumentIssueAt, row.DocumentIssueEscalated, session);
        return new Transaction(db, notifications, clock, rental, contract, row, stored);
    }

    private async Task<SigningSession> RestoreAsync(ContractSigningSessionRow stored, CancellationToken token)
    {
        var files = await db.Set<ContractFileRow>().AsNoTracking()
            .Where(file => file.Id == stored.SigningOriginalFileId || file.Id == stored.FullySignedFileId)
            .ToDictionaryAsync(file => file.Id, file => file.ToDocument(), token);
        var signatures = await db.Set<ContractSignatureRow>().AsNoTracking().Where(row => row.SigningSessionId == stored.Id)
            .Select(row => new ContractSignature(row.SignerParty, row.SignerUserId, row.SignedAt)).ToListAsync(token);
        return SigningSession.Restore(stored.Id, files[stored.SigningOriginalFileId], stored.CreatedAt, stored.Status,
            stored.FirstIssueAt, signatures, stored.FullySignedFileId is { } final ? files[final] : null);
    }

    private sealed class Transaction(TroneeDbContext db, BusinessNotificationPublisher notifications, TimeProvider clock,
        IRentalTransaction rental, RentalContract? contract, RentalContractRow? savedContract, ContractSigningSessionRow? savedSession)
        : IContractTransaction
    {
        private readonly List<ContractEvent> events = [];
        private readonly HashSet<SignerParty> savedSignatures = [.. contract?.Session?.Signatures.Select(signature => signature.Party) ?? []];

        public IRentalTransaction Rental => rental;
        public RentalContract? Contract { get; private set; } = contract;

        public void Create(RentalContract created)
        {
            if (Contract is not null)
                throw new InvalidOperationException("The rental request already has a contract.");
            Contract = created;
        }

        public void Enqueue(ContractEvent intent) => events.Add(intent);

        public async Task SaveAsync(CancellationToken cancellationToken)
        {
            if (Contract is not { } current)
                return;
            if (current.HasUnstoredState)
                throw new NotSupportedException("The contract has signing evidence or later changes that have no storage yet.");

            var now = clock.GetUtcNow();
            await SaveChangesAsync(current, now, cancellationToken);
            foreach (var intent in events)
                await notifications.PublishAsync(intent, current, now, cancellationToken);
            events.Clear();
        }

        private async Task SaveChangesAsync(RentalContract current, DateTimeOffset now, CancellationToken token)
        {
            var session = current.Session;
            var signatures = session?.Signatures.Where(signature => !savedSignatures.Contains(signature.Party)).ToArray() ?? [];
            var sessionRow = session is null ? null : new ContractSigningSessionRow
            {
                Id = session.Id,
                SigningOriginalFileId = session.Original.Id,
                FullySignedFileId = session.FinalDocument?.Id,
                Status = session.Stage,
                FirstIssueAt = session.FirstIssueAt,
                CreatedAt = session.OpenedAt
            };
            var contractRow = new RentalContractRow
            {
                RentalRequestId = current.RentalRequestId,
                PrimaryTenantUserId = current.PrimaryTenantUserId,
                StartDate = current.Terms.StartDate,
                EndDate = current.Terms.EndDate,
                MonthlyRent = current.Terms.MonthlyRent,
                PaymentDay = (short)current.Terms.PaymentDay,
                OccupantCount = current.Terms.OccupantCount,
                Status = current.Status,
                SigningDeadlineAt = session?.Deadline,
                DocumentIssueAt = current.DocumentIssueAt,
                DocumentIssueEscalated = current.DocumentIssueEscalated,
                CreatedAt = savedContract?.CreatedAt ?? now,
                UpdatedAt = savedContract?.UpdatedAt ?? now
            };
            if (contractRow == savedContract && sessionRow == savedSession && signatures.Length == 0)
                return;

            // Referenced rows first: the contract, its files, the session, then the signatures.
            contractRow = contractRow with { UpdatedAt = now };
            if (savedContract is null)
                await InsertAsync(contractRow, token);
            else
                await db.Set<RentalContractRow>().Where(row => row.RentalRequestId == contractRow.RentalRequestId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.PrimaryTenantUserId, contractRow.PrimaryTenantUserId)
                        .SetProperty(row => row.StartDate, contractRow.StartDate).SetProperty(row => row.EndDate, contractRow.EndDate)
                        .SetProperty(row => row.MonthlyRent, contractRow.MonthlyRent)
                        .SetProperty(row => row.PaymentDay, contractRow.PaymentDay)
                        .SetProperty(row => row.OccupantCount, contractRow.OccupantCount)
                        .SetProperty(row => row.Status, contractRow.Status)
                        .SetProperty(row => row.SigningDeadlineAt, contractRow.SigningDeadlineAt)
                        .SetProperty(row => row.DocumentIssueAt, contractRow.DocumentIssueAt)
                        .SetProperty(row => row.DocumentIssueEscalated, contractRow.DocumentIssueEscalated)
                        .SetProperty(row => row.UpdatedAt, contractRow.UpdatedAt), token);

            if (sessionRow is not null)
            {
                if (savedSession is null)
                    await InsertAsync(FileRow(contractRow, ContractFileKind.SigningOriginal, session!.Original, now), token);
                if (session!.FinalDocument is { } final && savedSession?.FullySignedFileId is null)
                    await InsertAsync(FileRow(contractRow, ContractFileKind.FullySigned, final, now), token);
                if (savedSession is null)
                    await InsertAsync(sessionRow, token);
                else if (sessionRow != savedSession)
                    await db.Set<ContractSigningSessionRow>().Where(row => row.Id == sessionRow.Id)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.FullySignedFileId, sessionRow.FullySignedFileId)
                            .SetProperty(row => row.Status, sessionRow.Status)
                            .SetProperty(row => row.FirstIssueAt, sessionRow.FirstIssueAt), token);
            }

            foreach (var signature in signatures)
            {
                await InsertAsync(new ContractSignatureRow
                {
                    SigningSessionId = sessionRow!.Id,
                    SignerParty = signature.Party,
                    SignerUserId = signature.SignerUserId,
                    SignedAt = signature.SignedAt
                }, token);
                savedSignatures.Add(signature.Party);
            }

            (savedContract, savedSession) = (contractRow, sessionRow);
        }

        private static ContractFileRow FileRow(RentalContractRow contract, ContractFileKind kind, SigningDocument document,
            DateTimeOffset now) => new()
            {
                Id = document.Id,
                RentalContractId = contract.RentalRequestId,
                FileKind = kind,
                ObjectKey = document.ObjectKey,
                Sha256Hash = Convert.FromHexString(document.Sha256 ??
                    throw new InvalidOperationException("A contract document needs the hash of its stored bytes.")),
                CreatedAt = now
            };

        private async Task InsertAsync(object row, CancellationToken token)
        {
            db.Add(row);
            await db.SaveChangesAsync(token);
            db.Entry(row).State = EntityState.Detached;
        }
    }
}
