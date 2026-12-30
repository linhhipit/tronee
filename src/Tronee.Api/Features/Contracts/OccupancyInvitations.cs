using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts;

internal sealed record OccupancyInvited(Guid RentalRequestId, Guid InvitationId) : ContractEvent(RentalRequestId);
internal sealed record InvitationView(Guid InvitationId, Guid ContractId, DateOnly MoveInDate, DateTimeOffset CreatedAt);
internal enum InvitationOutcome { Hidden, Unavailable, Accepted }

internal sealed class OccupancyInvitations(ContractTransactions transactions, TroneeDbContext db, TimeProvider clock)
{
    public ValueTask<InvitationOutcome> InviteAsync(ContractSide side, Guid actor, Guid id, Guid recipient,
        DateOnly moveIn, CancellationToken token) =>
        transactions.TransactLockedAsync<InvitationOutcome>(id, async (tx, _) =>
        {
            if (actor == Guid.Empty || tx.Contract is not { } contract ||
                !(side == ContractSide.Landlord && contract.IsManager(actor) ||
                  side == ContractSide.Tenant && contract.PrimaryTenantUserId == actor))
                return InvitationOutcome.Hidden;

            var workspace = side == ContractSide.Landlord ? RentalWorkspace.Landlord : RentalWorkspace.Tenant;
            if (!await tx.Rental.HasWorkspaceAccessAsync(actor, workspace, token))
                return InvitationOutcome.Hidden;

            var eligible = !contract.IsCurrentParty(recipient) &&
                await tx.Rental.HasWorkspaceAccessAsync(recipient, RentalWorkspace.Tenant, token);
            var now = clock.GetUtcNow();
            if (contract.HasDueTransfer(now) && side == ContractSide.Tenant)
                return InvitationOutcome.Hidden;
            if (!Open(contract, now) || moveIn < contract.Terms.StartDate || moveIn >= contract.Terms.EndDate)
                return InvitationOutcome.Unavailable;

            // A valid sender cannot use the result to look up someone else's account.
            if (eligible)
            {
                var count = contract.Invitations.Count;
                var invite = contract.InviteOccupant(recipient, moveIn, actor, now);
                if (invite is not null && count != contract.Invitations.Count)
                    tx.Enqueue(new OccupancyInvited(id, invite.Id));
            }

            return InvitationOutcome.Accepted;
        }, token, InvitationOutcome.Hidden, onHistoryMismatch: _ => Task.FromResult(InvitationOutcome.Hidden),
            requireMatchingDeadline: true);

    public async Task<(InvitationView? View, bool Expired)> FindAsync(Guid actor, Guid invitationId, CancellationToken token)
    {
        var id = await db.Set<OccupancyInvitationRow>().AsNoTracking()
            .Where(row => row.Id == invitationId && row.UserId == actor)
            .Select(row => (Guid?)row.RentalContractId).SingleOrDefaultAsync(token);
        if (id is null)
            return default;

        return await transactions.TransactLockedAsync<(InvitationView? View, bool Expired)>(id.Value, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || contract.FindInvitation(invitationId) is not { } invite ||
                invite.UserId != actor || contract.FindOccupant(invitationId) is not null ||
                contract.IsCurrentParty(actor) || !contract.IsCurrentInvitationIssuer(invite) ||
                invite.MoveInDate < contract.Terms.StartDate || invite.MoveInDate >= contract.Terms.EndDate ||
                !await tx.Rental.HasWorkspaceAccessAsync(actor, RentalWorkspace.Tenant, token))
                return default;

            var now = clock.GetUtcNow();
            if (!Open(contract, now))
                return (null, RentalContract.LocalDate(now) >= contract.Terms.EndDate);

            var view = new InvitationView(invite.Id, id.Value, invite.MoveInDate, invite.CreatedAt);
            return (view, false);
        }, token, onHistoryMismatch: _ => Task.FromResult<(InvitationView?, bool)>(default),
            requireMatchingDeadline: true, saveContract: false);
    }

    private static bool Open(RentalContract contract, DateTimeOffset now) =>
        contract.IsOperational && RentalContract.LocalDate(now) < contract.Terms.EndDate && !contract.HasDueTransfer(now);
}
