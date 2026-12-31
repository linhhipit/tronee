using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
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
            return new Transaction(db, notifications, clock, rental, rentalRequestId, null, null, null);

        var request = await rental.GetRequestAsync(rentalRequestId, cancellationToken)
            ?? throw new InvalidOperationException("The contract must belong to a rental request of this place.");
        var (contract, stored) = await new ContractHistoryReader(db).ReadAsync(row, HeldRentalRequest.From(request), cancellationToken);
        return new Transaction(db, notifications, clock, rental, rentalRequestId, contract, row, stored);
    }

    private sealed class Transaction(TroneeDbContext db, BusinessNotificationPublisher notifications, TimeProvider clock,
        IRentalTransaction rental, Guid rentalRequestId, RentalContract? contract, RentalContractRow? savedContract,
        ContractSigningSessionRow? savedSession)
        : IContractTransaction
    {
        private readonly List<ContractEvent> events = [];
        private readonly Dictionary<Guid, SavedAppendix> savedAppendices =
            contract?.Appendices.ToDictionary(appendix => appendix.Id, SavedAppendix.Of) ?? [];
        private readonly EarlyEndStorage earlyEnds = new(contract);
        private readonly OccupancyHistory occupancy = new(contract);
        private readonly HashSet<SignerParty> savedSignatures = [.. contract?.Session?.Signatures.Select(signature => signature.Party) ?? []];

        public Guid RentalRequestId => rentalRequestId;
        public IRentalTransaction Rental => rental;
        public DateTimeOffset? StoredSigningDeadline => savedContract?.SigningDeadlineAt;
        public RentalContract? Contract { get; private set; } = contract;

        public Task<bool> CutsIssuedPeriodAsync(DateOnly end, CancellationToken token) =>
            EarlyEndInvoices.OverlapAsync(db, rentalRequestId, end, token);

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
            if (current.RentalRequestId != rentalRequestId)
                throw new InvalidOperationException("Unexpected contract in the current transaction.");
            if (current.HasUnstoredState)
                throw new NotSupportedException("The contract has signing evidence or later changes that have no storage yet.");

            var now = clock.GetUtcNow();
            await SaveChangesAsync(current, now, cancellationToken);
            foreach (var appendix in current.Appendices)
                await SaveAppendixAsync(current.RentalRequestId, appendix, now, cancellationToken);
            await earlyEnds.SaveAsync(current, db, InsertAsync, cancellationToken);
            await occupancy.SaveAsync(current, db, InsertAsync, Enqueue, cancellationToken);
            foreach (var intent in events)
                await notifications.PublishAsync(intent, current, now, cancellationToken);
            events.Clear();
        }

        // A second confirmation only changes the end date. Check the whole prior snapshot
        // under the request lock before updating it in the same transaction as the decision.
        private async Task<RentalContractRow> ShortenAsync(RentalContractRow prior, DateOnly end, DateTimeOffset now,
            CancellationToken token)
        {
            var updated = await db.Set<RentalContractRow>().Where(row =>
                row.RentalRequestId == prior.RentalRequestId && row.PrimaryTenantUserId == prior.PrimaryTenantUserId &&
                row.StartDate == prior.StartDate && row.EndDate == prior.EndDate && row.MonthlyRent == prior.MonthlyRent &&
                row.PaymentDay == prior.PaymentDay && row.OccupantCount == prior.OccupantCount && row.Status == prior.Status &&
                row.ReturnedAt == prior.ReturnedAt && row.ReturnEvidenceReference == prior.ReturnEvidenceReference &&
                row.SigningDeadlineAt == prior.SigningDeadlineAt && row.DocumentIssueAt == prior.DocumentIssueAt &&
                row.DocumentIssueEscalated == prior.DocumentIssueEscalated &&
                row.CreatedAt == prior.CreatedAt && row.UpdatedAt == prior.UpdatedAt)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.EndDate, end)
                    .SetProperty(row => row.UpdatedAt, now), token);
            if (updated != 1)
                throw new DbUpdateConcurrencyException("The contract changed during early end confirmation.");
            return prior with { EndDate = end, UpdatedAt = now };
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
                ReturnedAt = current.PhysicalReturn?.At,
                ReturnEvidenceReference = current.PhysicalReturn?.EvidenceReference,
                SigningDeadlineAt = session?.Deadline,
                DocumentIssueAt = current.DocumentIssueAt,
                DocumentIssueEscalated = current.DocumentIssueEscalated,
                CreatedAt = savedContract?.CreatedAt ?? now,
                UpdatedAt = savedContract?.UpdatedAt ?? now
            };
            var physicalReturn = contractRow.ReadPhysicalReturn();
            if (savedContract?.ReadPhysicalReturn() is { } original && original != physicalReturn)
                throw new InvalidOperationException("A recorded physical return cannot be changed or removed.");

            if (earlyEnds.NewlyAgreed(current) is { } agreement)
            {
                if (savedContract is not { } prior || sessionRow != savedSession || signatures.Length != 0 ||
                    agreement.OriginalTerms.EndDate != prior.EndDate || agreement.Proposal.EndDate >= prior.EndDate ||
                    contractRow != prior with { EndDate = agreement.Proposal.EndDate })
                    throw new ContractHistoryMismatchException();

                savedContract = await ShortenAsync(prior, contractRow.EndDate, now, token);
                return;
            }

            if (contractRow == savedContract && sessionRow == savedSession && signatures.Length == 0)
                return;

            // Referenced rows first: the contract, its files, the session, then the signatures.
            contractRow = contractRow with { UpdatedAt = now };
            if (savedContract is not { } previous)
                await InsertAsync(contractRow, token);
            else
            {
                var updated = await db.Set<RentalContractRow>().Where(row => row.RentalRequestId == contractRow.RentalRequestId &&
                        row.ReturnedAt == previous.ReturnedAt && row.ReturnEvidenceReference == previous.ReturnEvidenceReference)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.PrimaryTenantUserId, contractRow.PrimaryTenantUserId)
                        .SetProperty(row => row.StartDate, contractRow.StartDate).SetProperty(row => row.EndDate, contractRow.EndDate)
                        .SetProperty(row => row.MonthlyRent, contractRow.MonthlyRent)
                        .SetProperty(row => row.PaymentDay, contractRow.PaymentDay)
                        .SetProperty(row => row.OccupantCount, contractRow.OccupantCount)
                        .SetProperty(row => row.Status, contractRow.Status)
                        .SetProperty(row => row.ReturnedAt, contractRow.ReturnedAt)
                        .SetProperty(row => row.ReturnEvidenceReference, contractRow.ReturnEvidenceReference)
                        .SetProperty(row => row.SigningDeadlineAt, contractRow.SigningDeadlineAt)
                        .SetProperty(row => row.DocumentIssueAt, contractRow.DocumentIssueAt)
                        .SetProperty(row => row.DocumentIssueEscalated, contractRow.DocumentIssueEscalated)
                        .SetProperty(row => row.UpdatedAt, contractRow.UpdatedAt), token);
                if (updated != 1)
                    throw new DbUpdateConcurrencyException("The rental contract or its physical return changed during the transaction.");
            }

            if (sessionRow is not null)
            {
                if (savedSession is null)
                    await InsertAsync(FileRow(contractRow.RentalRequestId, null, ContractFileKind.SigningOriginal, session!.Original, now), token);
                if (session!.FinalDocument is { } final && savedSession?.FullySignedFileId is null)
                    await InsertAsync(FileRow(contractRow.RentalRequestId, null, ContractFileKind.FullySigned, final, now), token);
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
                await InsertAsync(SignatureRow(sessionRow!.Id, signature), token);
                savedSignatures.Add(signature.Party);
            }

            (savedContract, savedSession) = (contractRow, sessionRow);
        }

        // The contract row is written first, so the terms never run ahead of the appendix that changed them.
        private async Task SaveAppendixAsync(Guid contractId, ContractAppendix appendix, DateTimeOffset now, CancellationToken token)
        {
            var current = SavedAppendix.Of(appendix);
            if (savedAppendices.TryGetValue(appendix.Id, out var saved) && saved == current)
                return;

            if (saved is null)
            {
                await InsertAsync(new ContractAppendixRow
                {
                    Id = appendix.Id,
                    RentalContractId = contractId,
                    CreatedByUserId = appendix.CreatedBy,
                    TenantUserId = appendix.BeforeTenant,
                    EffectiveDate = appendix.EffectiveDate,
                    NewEndDate = appendix.Changes.EndDate,
                    Status = appendix.Status,
                    CreatedAt = appendix.CreatedAt
                }, token);
                foreach (var change in AppendixChangeCodec.Write(appendix))
                    await InsertAsync(change, token);
            }
            else if (saved.Status != current.Status && await db.Set<ContractAppendixRow>()
                .Where(row => row.Id == appendix.Id && row.Status == saved.Status)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, appendix.Status), token) != 1)
                throw new InvalidOperationException("The appendix changed outside the locks of its contract.");

            if (appendix.Signing is { } signing)
            {
                if (saved?.Session is null)
                    await InsertAsync(FileRow(null, appendix.Id, ContractFileKind.SigningOriginal, signing.Original, now), token);
                if (appendix.FinalDocument is { } final && saved?.HasFinal is not true)
                    await InsertAsync(FileRow(null, appendix.Id, ContractFileKind.FullySigned, final, now), token);
                if (saved?.Session is null)
                    await InsertAsync(new ContractSigningSessionRow
                    {
                        Id = signing.SessionId,
                        SigningOriginalFileId = signing.Original.Id,
                        FullySignedFileId = appendix.FinalDocument?.Id,
                        Status = current.Session!.Value,
                        CreatedAt = signing.OpenedAt
                    }, token);
                else if (saved.Session != current.Session)
                    await db.Set<ContractSigningSessionRow>().Where(row => row.Id == signing.SessionId)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, current.Session!.Value)
                            .SetProperty(row => row.FullySignedFileId, appendix.FinalDocument == null ? null : (Guid?)appendix.FinalDocument.Id), token);
                foreach (var signature in appendix.Signatures.Skip(saved?.Signatures ?? 0))
                    await InsertAsync(SignatureRow(signing.SessionId, signature), token);
            }

            savedAppendices[appendix.Id] = current;
        }

        private static ContractSignatureRow SignatureRow(Guid sessionId, ContractSignature signature) => new()
        {
            SigningSessionId = sessionId,
            SignerParty = signature.Party,
            SignerUserId = signature.SignerUserId,
            SignedAt = signature.SignedAt
        };

        private static ContractFileRow FileRow(Guid? contractId, Guid? appendixId, ContractFileKind kind, SigningDocument document,
            DateTimeOffset now) => new()
            {
                Id = document.Id,
                RentalContractId = contractId,
                ContractAppendixId = appendixId,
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
    // What the tables hold about an appendix. Everything else about it is written once, with the draft.
    private sealed record SavedAppendix(AppendixStatus Status, SigningStage? Session, bool HasFinal, int Signatures)
    {
        public static SavedAppendix Of(ContractAppendix appendix) => new(appendix.Status, appendix.Signing is null ? null : appendix.Status switch
        {
            AppendixStatus.PendingSignatures => SigningStage.AwaitingSignatures,
            AppendixStatus.AwaitingDocument => SigningStage.Finalizing,
            AppendixStatus.Withdrawn or AppendixStatus.Declined or AppendixStatus.Expired => SigningStage.Expired,
            _ => SigningStage.Completed
        }, appendix.FinalDocument is not null, appendix.Signatures.Count);
    }
}
