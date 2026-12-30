using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

// The contract transaction holds the target and request locks. Historical stays
// can predate invitations, but every newly confirmed stay needs its own invitation.
internal sealed class OccupancyHistory(RentalContract? original)
{
    private Dictionary<Guid, OccupancyInvitation> invitations = original?.Invitations.ToDictionary(x => x.Id) ?? [];
    private Dictionary<Guid, ContractOccupant> stays = original?.Occupants.ToDictionary(x => x.Id) ?? [];

    internal async Task SaveAsync(RentalContract contract, TroneeDbContext db,
        Func<object, CancellationToken, Task> insert, Action<ContractEvent> enqueue, CancellationToken token)
    {
        var currentInvitations = contract.Invitations.ToDictionary(x => x.Id);
        var currentStays = contract.Occupants.ToDictionary(x => x.Id);
        if (invitations.Any(pair => currentInvitations.GetValueOrDefault(pair.Key) != pair.Value) ||
            stays.Keys.Any(id => !currentStays.ContainsKey(id)))
            throw new InvalidOperationException("Occupancy history cannot be removed or replaced.");

        foreach (var invite in currentInvitations.Values)
        {
            if (invitations.ContainsKey(invite.Id))
                continue;
            if (invite.RentalContractId != contract.RentalRequestId || stays.ContainsKey(invite.Id))
                throw new InvalidOperationException("Invalid invitation identity.");

            await insert(new OccupancyInvitationRow(invite.Id, invite.RentalContractId, invite.IssuerId,
                invite.UserId, invite.MoveInDate, invite.CreatedAt), token);
        }

        foreach (var stay in currentStays.Values)
        {
            if (!stays.TryGetValue(stay.Id, out var prior))
            {
                if (stay.RentalContractId != contract.RentalRequestId ||
                    !currentInvitations.TryGetValue(stay.Id, out var invite) ||
                    invite.UserId != stay.UserId || invite.MoveInDate != stay.MoveInDate)
                    throw new InvalidOperationException("Missing matching occupancy invitation.");

                await insert(stay, token);
                continue;
            }

            if (prior == stay)
                continue;
            if (stay != prior with { MoveOutDate = stay.MoveOutDate } ||
                stay.MoveOutDate is not { } end || end <= stay.MoveInDate || end >= prior.MoveOutDate)
                throw new InvalidOperationException("Only an earlier end of stay can be recorded.");

            var count = await db.Set<ContractOccupant>()
                .Where(row => row.Id == stay.Id && row.RentalContractId == contract.RentalRequestId &&
                    row.MoveOutDate == prior.MoveOutDate)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.MoveOutDate, stay.MoveOutDate), token);
            if (count != 1)
                throw new DbUpdateConcurrencyException("The stored stay changed during confirmation.");
            enqueue(new OccupancyEnded(contract.RentalRequestId, stay.Id, end));
        }

        invitations = currentInvitations;
        stays = currentStays;
    }
}
