using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.Api.Features.Contracts;

internal sealed record EarlyEndView(Guid ProposalId, string Status, DateOnly EndDate, string PaymentPlan,
    string DepositPlan, DateTimeOffset? LandlordConfirmedAt, DateTimeOffset? TenantConfirmedAt)
{
    internal static EarlyEndView From(EarlyEndAgreement agreement)
    {
        var proposal = agreement.Proposal;
        return new(proposal.ProposalId, agreement.Status.ToString(), proposal.EndDate, proposal.PaymentPlan,
            proposal.DepositPlan, agreement.LandlordConfirmedAt, agreement.TenantConfirmedAt);
    }
}

internal sealed partial class ContractQueries
{
    internal Task<Guid[]> EarlyEndIdsAsync(Guid contractId, Guid actor, CancellationToken token) =>
        db.Set<EarlyEndRow>().Where(row => row.RentalContractId == contractId &&
            (row.Tenant == actor || row.Landlord == actor)).Select(row => row.ProposalId).ToArrayAsync(token);

    internal async Task<EarlyEndView?> FindEarlyEndAsync(ContractSide side, Guid actor, Guid id, Guid proposalId,
        CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        // A former tenant may still see their original contract, but not these payment arrangements.
        var record = await VisibleTo(side, actor).Where(x => x.Contract.RentalRequestId == id &&
            db.Set<AuthUser>().Any(user => user.Id == actor && user.VerifiedAt != null &&
                (user.Role == AuthRoles.Landlord || side == ContractSide.Tenant && user.Role == AuthRoles.Tenant)) &&
            (side == ContractSide.Landlord || x.Contract.PrimaryTenantUserId == actor) &&
            db.Set<EarlyEndRow>().Any(e => e.RentalContractId == id && e.ProposalId == proposalId &&
                e.Landlord == x.LandlordId && e.Tenant == x.Contract.PrimaryTenantUserId))
            .Select(x => new { x.Contract, x.Request, x.LandlordId, x.RoomCapacity }).SingleOrDefaultAsync(token);
        if (record is null)
            return null;

        try
        {
            var request = record.Request.ToDomain(record.LandlordId, record.RoomCapacity);
            var (contract, _) = await new ContractHistoryReader(db).ReadAsync(record.Contract, HeldRentalRequest.From(request), token);
            if (contract.HasDueTransfer(clock.GetUtcNow()) ||
                contract.ReadEarlyEnd(actor, proposalId).Agreement is not { } agreement)
                return null;

            return EarlyEndView.From(agreement);
        }
        catch (InvalidOperationException error) when (error is ContractHistoryMismatchException || AppendixChangeCodec.IsUnreadable(error))
        {
            return null;
        }
    }
}
