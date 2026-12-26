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

internal sealed class ContractAppendixQueries(TroneeDbContext db, ContractQueries contracts)
{
    private const int PageSize = 20;

    /// <summary>Null when this person cannot see the contract.</summary>
    public async Task<AppendixPage?> ListAsync(ContractSide side, Guid actorId, Guid contractId, int offset, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (!await contracts.CanSeeAsync(side, actorId, contractId, token))
            return null;

        var appendices = VisibleTo(side, actorId, contractId);
        var total = await appendices.CountAsync(token);
        var page = await appendices.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Skip(offset).Take(PageSize).ToListAsync(token);
        return new(await DetailsAsync(page, token), total, offset, PageSize);
    }

    public async Task<(bool ContractFound, AppendixDetail? Appendix)> FindAsync(ContractSide side, Guid actorId, Guid contractId,
        Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (!await contracts.CanSeeAsync(side, actorId, contractId, token))
            return (false, null);

        var rows = await VisibleTo(side, actorId, contractId).Where(row => row.Id == id).ToListAsync(token);
        return (true, (await DetailsAsync(rows, token)).SingleOrDefault());
    }

    // A tenant sees an appendix once they were asked to sign it, and only one that names them as a party.
    private IQueryable<ContractAppendixRow> VisibleTo(ContractSide side, Guid actorId, Guid contractId)
    {
        var appendices = db.Set<ContractAppendixRow>().AsNoTracking().Where(row => row.RentalContractId == contractId);
        if (side == ContractSide.Landlord)
            return appendices;

        var incoming = JsonSerializer.Serialize(actorId, JsonSerializerOptions.Web);
        return appendices.Where(row => row.Status != AppendixStatus.Draft && row.Status != AppendixStatus.Cancelled &&
            (row.TenantUserId == actorId || db.Set<ContractAppendixChangeRow>().Any(change => change.ContractAppendixId == row.Id &&
                change.ChangeKey == AppendixChangeKey.PrimaryTenant && change.NewValue == incoming)));
    }

    private async Task<IReadOnlyList<AppendixDetail>> DetailsAsync(IReadOnlyList<ContractAppendixRow> rows, CancellationToken token)
    {
        if (rows.Count == 0)
            return [];

        var ids = rows.Select(row => row.Id).ToArray();
        var changes = (await db.Set<ContractAppendixChangeRow>().AsNoTracking().Where(change => ids.Contains(change.ContractAppendixId))
            .ToListAsync(token)).ToLookup(change => change.ContractAppendixId);
        var signatures = (await (from file in db.Set<ContractFileRow>().AsNoTracking()
                                 where file.ContractAppendixId != null && ids.Contains(file.ContractAppendixId.Value)
                                 join session in db.Set<ContractSigningSessionRow>() on file.Id equals session.SigningOriginalFileId
                                 join signature in db.Set<ContractSignatureRow>() on session.Id equals signature.SigningSessionId
                                 orderby signature.SignedAt, signature.SignerParty
                                 select new { file.ContractAppendixId, signature.SignerParty, signature.SignedAt })
            .ToListAsync(token)).ToLookup(signature => signature.ContractAppendixId!.Value);
        return [.. rows.Select(row =>
        {
            var (changed, previous) = AppendixChangeCodec.Read(row, changes[row.Id]);
            return new AppendixDetail(row.Id, row.RentalContractId, row.Status.ToString(), row.EffectiveDate, [.. Terms(changed, previous)],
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
