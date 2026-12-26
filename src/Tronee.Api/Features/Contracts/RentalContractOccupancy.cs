using Tronee.Api.Features.Occupancy;

namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    private readonly List<OccupancyInvitation> invitations = [];
    private readonly List<ContractOccupant> occupants = [];

    internal IReadOnlyList<ContractOccupant> Occupants => occupants.AsReadOnly();

    internal OccupancyInvitation InviteOccupant(Guid user, DateOnly moveIn)
    {
        var invitation = invitations.Find(x => x.UserId == user && x.MoveInDate == moveIn);
        if (invitation is null)
        {
            invitation = new(Guid.NewGuid(), user, moveIn);
            invitations.Add(invitation);
        }

        return invitation;
    }

    internal OccupancyInvitation? FindInvitation(Guid id) => invitations.Find(x => x.Id == id);
    internal ContractOccupant? FindOccupant(Guid id) => occupants.Find(x => x.Id == id);

    internal ContractOccupant? ConfirmOccupant(OccupancyInvitation invite, DateTimeOffset now)
    {
        var related = occupants.Where(x => x.Overlaps(invite.MoveInDate, Terms.EndDate)).ToArray();
        if (related.Any(x => x.UserId == invite.UserId) ||
            BillingTerms(invite.MoveInDate, Terms.EndDate).Any(slice => slice.BillToUserId == invite.UserId ||
                !Fits(related, slice.Start, slice.EndExclusive, slice.OccupantCount - 1, adding: true)))
        {
            return null;
        }

        var occupant = new ContractOccupant(invite.Id, RentalRequestId, invite.UserId, invite.MoveInDate, null, now);
        occupants.Add(occupant);
        return occupant;
    }

    internal bool CanEndOccupants(DateOnly effective, IReadOnlyList<Guid> endIds) =>
        endIds.All(id => id != Guid.Empty && FindOccupant(id) is { } stay &&
            stay.MoveInDate < effective && (stay.MoveOutDate is null || stay.MoveOutDate > effective));

    internal bool TryChangeOccupants(DateOnly effective, int total, Guid primary, DateOnly newEnd, IReadOnlyList<Guid> endIds)
    {
        if (occupants.Any(x => x.MoveInDate >= newEnd) || !CanEndOccupants(effective, endIds))
        {
            return false;
        }

        var ending = occupants.Where(x => x.MoveInDate < effective &&
            (x.MoveOutDate is null || x.MoveOutDate > effective) &&
            (endIds.Contains(x.Id) || x.UserId == primary)).Select(x => x.Id).ToHashSet();
        var retained = occupants.Where(x => !ending.Contains(x.Id) && x.Overlaps(effective, newEnd)).ToArray();
        if (retained.Any(x => x.UserId == primary) || !Fits(retained, effective, newEnd, total - 1, adding: false))
        {
            return false;
        }

        CloseOccupancy(effective, o => ending.Contains(o.Id));
        return true;
    }

    internal void CloseOccupancy(DateOnly date, Func<ContractOccupant, bool> shouldClose)
    {
        for (var i = 0; i < occupants.Count; i++)
        {
            var occupant = occupants[i];
            if (shouldClose(occupant) && occupant.MoveInDate < date &&
                (occupant.MoveOutDate is null || occupant.MoveOutDate > date))
            {
                occupants[i] = occupant with { MoveOutDate = date };
            }
        }
    }

    private static bool Fits(ContractOccupant[] links, DateOnly from, DateOnly until,
        int capacity, bool adding)
    {
        var boundaries = links.Select(x => x.MoveInDate).Where(x => x > from && x < until).Append(from);
        return boundaries.All(day => links.Count(x => x.MoveInDate <= day &&
            (x.MoveOutDate is null || x.MoveOutDate > day)) + (adding ? 1 : 0) <= capacity);
    }
}
