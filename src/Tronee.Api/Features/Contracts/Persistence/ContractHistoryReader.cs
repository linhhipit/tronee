using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

// Both the locked writer and read-only snapshots must replay the same contract evidence.
internal sealed class ContractHistoryReader(TroneeDbContext db)
{
    internal async Task<(RentalContract Contract, ContractSigningSessionRow? Session)> ReadAsync(
        RentalContractRow row, HeldRentalRequest source, CancellationToken cancellationToken)
    {
        var rentalRequestId = row.RentalRequestId;
        var sessions = await ContractPersistence.Sessions(db, rentalRequestId).Take(2).ToListAsync(cancellationToken);
        if (sessions.Count > 1)
            throw new ContractHistoryMismatchException();
        var stored = sessions.SingleOrDefault();
        var session = stored is null ? null : await RestoreAsync(rentalRequestId, stored, cancellationToken);
        var appendices = await AppendicesAsync(rentalRequestId, cancellationToken);
        var occupants = await db.Set<ContractOccupant>().AsNoTracking().Where(occupant => occupant.RentalContractId == rentalRequestId)
            .OrderBy(occupant => occupant.CreatedAt).ThenBy(occupant => occupant.Id).ToListAsync(cancellationToken);
        var invitations = await db.Set<OccupancyInvitationRow>().AsNoTracking()
            .Where(invitation => invitation.RentalContractId == rentalRequestId)
            .OrderBy(invitation => invitation.CreatedAt).ThenBy(invitation => invitation.Id)
            .Select(row => new OccupancyInvitation(row.Id, row.UserId, row.MoveInDate, row.RentalContractId,
                row.IssuerId, row.CreatedAt)).ToListAsync(cancellationToken);
        var earlyEnds = await db.Set<EarlyEndRow>().AsNoTracking().Where(x => x.RentalContractId == rentalRequestId)
            .ToListAsync(cancellationToken);
        if (earlyEnds.Count > 0 && session?.Deadline != row.SigningDeadlineAt)
            throw new ContractHistoryMismatchException();
        var contract = RentalContract.Restore(source, row.PrimaryTenantUserId,
            new(row.StartDate, row.EndDate, row.MonthlyRent, row.PaymentDay, row.OccupantCount, source.Terms.Rules),
            row.Status, row.DocumentIssueAt, row.DocumentIssueEscalated, session, appendices, occupants, row.ReadPhysicalReturn(),
            invitations, earlyEnds.Select(EarlyEndStorage.Read), microsecondObstacles: true);
        return (contract, stored);
    }

    private async Task<List<ContractAppendix>> AppendicesAsync(Guid rentalRequestId, CancellationToken token)
    {
        var rows = await db.Set<ContractAppendixRow>().AsNoTracking().Where(row => row.RentalContractId == rentalRequestId)
            .ToListAsync(token);
        if (rows.Count == 0)
            return [];

        var ids = rows.Select(row => row.Id).ToArray();
        var changes = (await db.Set<ContractAppendixChangeRow>().AsNoTracking().Where(row => ids.Contains(row.ContractAppendixId))
            .ToListAsync(token)).ToLookup(row => row.ContractAppendixId);
        var files = await db.Set<ContractFileRow>().AsNoTracking()
            .Where(file => file.ContractAppendixId != null && ids.Contains(file.ContractAppendixId.Value)).ToDictionaryAsync(file => file.Id, token);
        var fileIds = files.Keys.ToArray();
        var sessions = new Dictionary<Guid, ContractSigningSessionRow>();
        var records = await db.Set<ContractSigningSessionRow>().AsNoTracking()
            .Where(session => fileIds.Contains(session.SigningOriginalFileId))
            .ToListAsync(token);
        foreach (var record in records)
        {
            var original = files[record.SigningOriginalFileId];
            if (original.FileKind != ContractFileKind.SigningOriginal ||
                !sessions.TryAdd(original.ContractAppendixId!.Value, record) ||
                record.FullySignedFileId is { } finalId &&
                (!files.TryGetValue(finalId, out var signed) || signed.ContractAppendixId != original.ContractAppendixId ||
                 signed.FileKind != ContractFileKind.FullySigned))
                throw new ContractHistoryMismatchException();
        }
        var sessionIds = sessions.Values.Select(session => session.Id).ToArray();
        var signatures = (sessions.Count == 0 ? [] : await db.Set<ContractSignatureRow>().AsNoTracking()
            .Where(row => sessionIds.Contains(row.SigningSessionId)).ToListAsync(token)).ToLookup(row => row.SigningSessionId);

        return [.. rows.Select(row =>
        {
            var (changed, previous) = AppendixChangeCodec.Read(row, changes[row.Id]);
            var appendix = new ContractAppendix(row.Id, row.CreatedByUserId, row.TenantUserId, row.EffectiveDate, changed, previous, row.CreatedAt);
            var session = sessions.GetValueOrDefault(row.Id);
            if (changed.Transfer is not null)
            {
                var expected = row.Status switch
                {
                    AppendixStatus.PendingSignatures => SigningStage.AwaitingSignatures,
                    AppendixStatus.AwaitingDocument => SigningStage.Finalizing,
                    AppendixStatus.Signed or AppendixStatus.Applied or AppendixStatus.Conflict => SigningStage.Completed,
                    AppendixStatus.Expired => SigningStage.Expired,
                    _ => session?.Status
                };
                if (session?.Status != expected)
                    throw new ContractHistoryMismatchException();
            }
            if (session is not null)
            {
                if (row.Status is AppendixStatus.Draft or AppendixStatus.Cancelled)
                    throw new ContractHistoryMismatchException();
                appendix.Restore(row.Status, new(session.Id, files[session.SigningOriginalFileId].ToDocument(), session.CreatedAt),
                    signatures[session.Id].Select(signature => new ContractSignature(signature.SignerParty, signature.SignerUserId, signature.SignedAt)),
                    session.FullySignedFileId is { } final ? files[final].ToDocument() : null);
            }
            else
                appendix.Restore(row.Status, null, [], null);
            return appendix;
        })];
    }

    private async Task<SigningSession> RestoreAsync(Guid id, ContractSigningSessionRow stored, CancellationToken token)
    {
        var files = await db.Set<ContractFileRow>().AsNoTracking()
            .Where(file => file.RentalContractId == id && file.ContractAppendixId == null &&
                (file.Id == stored.SigningOriginalFileId && file.FileKind == ContractFileKind.SigningOriginal ||
                 file.Id == stored.FullySignedFileId && file.FileKind == ContractFileKind.FullySigned))
            .ToDictionaryAsync(file => file.Id, file => file.ToDocument(), token);
        if (files.Count != (stored.FullySignedFileId.HasValue ? 2 : 1))
            throw new ContractHistoryMismatchException();
        var signatures = await db.Set<ContractSignatureRow>().AsNoTracking().Where(row => row.SigningSessionId == stored.Id)
            .Select(row => new ContractSignature(row.SignerParty, row.SignerUserId, row.SignedAt)).ToListAsync(token);
        return SigningSession.Restore(stored.Id, files[stored.SigningOriginalFileId], stored.CreatedAt, stored.Status,
            stored.FirstIssueAt, signatures, stored.FullySignedFileId is { } final ? files[final] : null);
    }
}
