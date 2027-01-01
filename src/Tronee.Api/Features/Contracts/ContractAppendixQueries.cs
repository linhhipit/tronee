using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts;

internal sealed record AppendixPage(IReadOnlyList<AppendixDetail> Items, int Total, int Offset, int Limit);
internal sealed record AppendixChangeDetail(string Key, object? Old, object? New);
internal sealed record AppendixSignature(string Party, DateTimeOffset SignedAt);
internal sealed record AppendixDetail(Guid Id, Guid ContractId, string Status, DateOnly EffectiveDate,
    IReadOnlyList<AppendixChangeDetail> Changes, IReadOnlyList<AppendixSignature> Signatures, DateTimeOffset CreatedAt);

internal sealed class ContractAppendixQueries(TroneeDbContext db, ContractQueries contracts, TimeProvider clock)
{
    private const int PageSize = 20;

    /// <summary>Null when neither the contract nor a released appendix is visible.</summary>
    public async Task<AppendixPage?> ListAsync(ContractSide side, Guid actorId, Guid contractId, int offset, CancellationToken token)
    {
        var today = RentalContract.LocalDate(clock.GetUtcNow());
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (!await CanBrowseAsync(side, actorId, contractId, token))
            return null;

        var appendices = VisibleTo(side, actorId, contractId);
        var total = await appendices.CountAsync(token);
        var page = await appendices.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Skip(offset).Take(PageSize).ToListAsync(token);
        return new(await DetailsAsync(page, today, token), total, offset, PageSize);
    }

    public async Task<(bool ContractFound, AppendixDetail? Appendix)> FindAsync(ContractSide side, Guid actorId, Guid contractId,
        Guid id, CancellationToken token)
    {
        var today = RentalContract.LocalDate(clock.GetUtcNow());
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (!await CanBrowseAsync(side, actorId, contractId, token))
            return (false, null);

        var rows = await VisibleTo(side, actorId, contractId).Where(row => row.Id == id).ToListAsync(token);
        return (true, (await DetailsAsync(rows, today, token)).SingleOrDefault());
    }

    // An incoming or intermediate tenant can see their own released appendices without
    // gaining access to the original contract, its signing session or its files.
    private async Task<bool> CanBrowseAsync(ContractSide side, Guid actorId, Guid contractId, CancellationToken token) =>
        await contracts.VerifiedWorkspaceActors(side).ContainsAsync(actorId, token) &&
        (await contracts.CanSeeAsync(side, actorId, contractId, token) ||
            side == ContractSide.Tenant && await VisibleTo(side, actorId, contractId).AnyAsync(token));

    // A tenant sees an appendix once they were asked to sign it, and only one that names them as a party.
    private IQueryable<ContractAppendixRow> VisibleTo(ContractSide side, Guid actorId, Guid contractId)
    {
        var appendices = db.Set<ContractAppendixRow>().AsNoTracking().Where(row => row.RentalContractId == contractId);
        var released = ReleasedIds(contractId);
        if (side == ContractSide.Landlord)
            return appendices.Where(row => row.Status == AppendixStatus.Draft || row.Status == AppendixStatus.Cancelled ||
                released.Contains(row.Id));

        var incoming = JsonSerializer.Serialize(actorId, JsonSerializerOptions.Web);
        return appendices.Where(row => released.Contains(row.Id) &&
            (row.TenantUserId == actorId || db.Set<ContractAppendixChangeRow>().Any(change => change.ContractAppendixId == row.Id &&
                change.ChangeKey == AppendixChangeKey.PrimaryTenant && change.NewValue == incoming)));
    }

    // Validate before counting or paging. A pending invitation can have no signatures yet.
    // Count all sessions, including those linked through the wrong kind of file.
    private IQueryable<Guid> ReleasedIds(Guid contractId) => db.Database.SqlQuery<Guid>($"""
        SELECT a."Id" AS "Value"
        FROM "ContractAppendices" a
        JOIN "ContractFiles" f ON f."ContractAppendixId" = a."Id" AND f."FileKind" = 'SigningOriginal'
        JOIN "ContractSigningSessions" s ON s."SigningOriginalFileId" = f."Id"
        LEFT JOIN "ContractAppendixChanges" t ON t."ContractAppendixId" = a."Id" AND t."ChangeKey" = 'PrimaryTenant'
        WHERE a."RentalContractId" = {contractId} AND a."Status" NOT IN ('Draft', 'Cancelled')
          AND NOT EXISTS (
              SELECT 1 FROM "ContractFiles" other
              JOIN "ContractSigningSessions" extra ON extra."SigningOriginalFileId" = other."Id"
              WHERE other."ContractAppendixId" = a."Id" AND extra."Id" <> s."Id")
          AND (s."FullySignedFileId" IS NULL OR EXISTS (
              SELECT 1 FROM "ContractFiles" final
              WHERE final."Id" = s."FullySignedFileId" AND final."FileKind" = 'FullySigned'
                AND final."ContractAppendixId" = a."Id"))
          AND (a."Status" <> 'Expired' OR t."Id" IS NOT NULL)
          AND (t."Id" IS NOT NULL) = EXISTS (
              SELECT 1 FROM "ContractAppendixChanges" terms
              WHERE terms."ContractAppendixId" = a."Id" AND terms."ChangeKey" = 'TransferTerms')
          AND (t."Id" IS NULL OR (t."OldValue" = to_jsonb(a."TenantUserId") AND t."NewValue" IS NOT NULL))
          AND s."Status" = CASE
              WHEN a."Status" = 'PendingSignatures' THEN 'AwaitingSignatures'
              WHEN a."Status" = 'AwaitingDocument' THEN 'Finalizing'
              WHEN a."Status" IN ('Withdrawn', 'Declined', 'Expired') THEN 'Expired'
              ELSE 'Completed' END
          AND (s."FullySignedFileId" IS NOT NULL) = (s."Status" = 'Completed')
          AND NOT EXISTS (
              SELECT 1 FROM "ContractSignatures" sig WHERE sig."SigningSessionId" = s."Id"
              AND CASE sig."SignerParty"
                  WHEN 'Landlord' THEN sig."SignerUserId" <> a."CreatedByUserId"
                  WHEN 'Tenant' THEN sig."SignerUserId" <> a."TenantUserId"
                  WHEN 'IncomingTenant' THEN t."NewValue" IS DISTINCT FROM to_jsonb(sig."SignerUserId")
                  ELSE true END)
          AND ((SELECT count(*) FROM "ContractSignatures" sig WHERE sig."SigningSessionId" = s."Id")
               = CASE WHEN t."Id" IS NULL THEN 2 ELSE 3 END)
              = (s."Status" IN ('Finalizing', 'Completed'))
        """);

    private async Task<IReadOnlyList<AppendixDetail>> DetailsAsync(IReadOnlyList<ContractAppendixRow> rows,
        DateOnly today, CancellationToken token)
    {
        if (rows.Count == 0)
            return [];

        var ids = rows.Select(row => row.Id).ToArray();
        var changes = (await db.Set<ContractAppendixChangeRow>().AsNoTracking().Where(change => ids.Contains(change.ContractAppendixId))
            .ToListAsync(token)).ToLookup(change => change.ContractAppendixId);
        var signatures = (await (from file in db.Set<ContractFileRow>().AsNoTracking()
                                 where file.ContractAppendixId != null && ids.Contains(file.ContractAppendixId.Value)
                                     && file.FileKind == ContractFileKind.SigningOriginal
                                 join session in db.Set<ContractSigningSessionRow>() on file.Id equals session.SigningOriginalFileId
                                 join signature in db.Set<ContractSignatureRow>() on session.Id equals signature.SigningSessionId
                                 orderby signature.SignedAt, signature.SignerParty
                                 select new { file.ContractAppendixId, signature.SignerParty, signature.SignedAt })
            .ToListAsync(token)).ToLookup(signature => signature.ContractAppendixId!.Value);
        return [.. rows.Select(row =>
        {
            var (changed, previous) = AppendixChangeCodec.Read(row, changes[row.Id]);
            var status = ContractAppendix.StatusOn(row.Status, changed.Transfer is not null, row.EffectiveDate, today);
            return new AppendixDetail(row.Id, row.RentalContractId, status.ToString(), row.EffectiveDate, [.. Terms(changed, previous)],
                [.. signatures[row.Id].Select(signature => new AppendixSignature(signature.SignerParty.ToString(), signature.SignedAt))],
                row.CreatedAt);
        })];
    }

    // A transfer and the end of a stay name other people. They get their own fields when they can be drafted.
    private static IEnumerable<AppendixChangeDetail> Terms(AppendixChanges changed, AppendixChanges previous)
    {
        if (changed.MonthlyRent is { } rent) yield return new(nameof(changed.MonthlyRent), previous.MonthlyRent, rent);
        if (changed.PaymentDay is { } day) yield return new(nameof(changed.PaymentDay), previous.PaymentDay, day);
        if (changed.EndDate is { } end) yield return new(nameof(changed.EndDate), previous.EndDate, end);
        if (changed.OccupantCount is { } occupants) yield return new(nameof(changed.OccupantCount), previous.OccupantCount, occupants);
        if (changed.Rules is { } rules) yield return new(nameof(changed.Rules), previous.Rules, rules);
    }
}
