using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.Api.Features.Contracts;

internal sealed record ContractSigningProgress(Guid? SessionId, string Stage, DateTimeOffset? DeadlineAt,
    DateTimeOffset? TenantSignedAt, DateTimeOffset? LandlordSignedAt, string? Message, IReadOnlyList<string> RecoveryActions);

internal sealed partial class ContractQueries
{
    public async Task<ContractSigningProgress?> FindSigningAsync(ContractSide side, Guid actorId, Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        // A transfer gives access to the contract, but not to the previous tenant's signing session.
        var parties = await VisibleTo(side, actorId)
            .Where(row => row.Contract.RentalRequestId == id && (side == ContractSide.Landlord || row.Request.ApplicantUserId == actorId))
            .Select(row => new { row.Contract, row.Request.ApplicantUserId, row.LandlordId })
            .SingleOrDefaultAsync(token);
        return parties is null ? null : await ReadSigningAsync(parties.Contract, parties.ApplicantUserId, parties.LandlordId, token);
    }

    private async Task<ContractSigningProgress> ReadSigningAsync(RentalContractRow contract, Guid tenant, Guid landlord,
        CancellationToken token)
    {
        var id = contract.RentalRequestId;
        // Without a durable current-session pointer we cannot choose between multiple originals or attempts.
        var files = db.Set<ContractFileRow>().AsNoTracking().Where(file => file.RentalContractId == id);
        var sessions = await ContractPersistence.Sessions(db, id)
            .Select(session => new
            {
                session.Id,
                session.Status,
                Original = files.Any(file => file.Id == session.SigningOriginalFileId && file.FileKind == ContractFileKind.SigningOriginal),
                Final = files.Any(file => file.Id == session.FullySignedFileId && file.FileKind == ContractFileKind.FullySigned)
            }).Take(2).ToListAsync(token);
        if (sessions.Count != 1 || !sessions[0].Original || contract.DocumentIssueEscalated)
            return Recovery();

        var session = sessions[0];
        var signatures = await db.Set<ContractSignatureRow>().AsNoTracking()
            .Where(row => row.SigningSessionId == session.Id)
            .Select(row => new { row.SignerParty, row.SignerUserId, row.SignedAt }).ToListAsync(token);
        var tenantAt = signatures.SingleOrDefault(row => row.SignerParty == SignerParty.Tenant && row.SignerUserId == tenant)?.SignedAt;
        var landlordAt = signatures.SingleOrDefault(row => row.SignerParty == SignerParty.Landlord && row.SignerUserId == landlord)?.SignedAt;
        var consistent = session.Status switch
        {
            SigningStage.Completed => session.Final && tenantAt.HasValue && landlordAt.HasValue &&
                contract.Status is not (RentalContractStatus.Preparing or RentalContractStatus.PendingSignatures or RentalContractStatus.SigningExpired),
            SigningStage.Expired => contract.Status == RentalContractStatus.SigningExpired && signatures.Count < 2,
            _ => contract.Status == RentalContractStatus.PendingSignatures
        };
        if (!consistent || signatures.Count != (tenantAt.HasValue ? 1 : 0) + (landlordAt.HasValue ? 1 : 0))
            return Recovery();

        return Progress(session.Status, session.Id, contract.SigningDeadlineAt, tenantAt, landlordAt);

        ContractSigningProgress Recovery() => Progress(contract.DocumentIssueEscalated
            ? SigningStage.OperationalReview : SigningStage.DocumentRecovery, null, null, null, null);
    }

    private static ContractSigningProgress Progress(SigningStage stage, Guid? sessionId, DateTimeOffset? deadline,
        DateTimeOffset? tenantAt, DateTimeOffset? landlordAt) =>
        new(sessionId, stage.ToString(), deadline, tenantAt, landlordAt, ContractSigningView.MessageFor(stage), ContractSigningView.ActionsFor(stage));
}
