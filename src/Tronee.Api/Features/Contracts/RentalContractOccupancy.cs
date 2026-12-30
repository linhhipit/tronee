using Tronee.Api.Features.Occupancy;

namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    private readonly List<OccupancyInvitation> invitations = [];
    private readonly List<ContractOccupant> occupants = [];

    internal IReadOnlyList<OccupancyInvitation> Invitations => invitations.AsReadOnly();
    internal IReadOnlyList<ContractOccupant> Occupants => occupants.AsReadOnly();

    internal OccupancyInvitation? InviteOccupant(Guid user, DateOnly moveIn, Guid issuer, DateTimeOffset now)
    {
        if (HasDueTransfer(now))
            return null;

        var invitation = invitations.Find(x => x.UserId == user && x.MoveInDate == moveIn);
        if (invitation is not null)
            return IsCurrentInvitationIssuer(invitation) ? invitation : null;

        invitation = new(Guid.NewGuid(), user, moveIn, RentalRequestId, issuer, now);
        if (!IsCurrentInvitationIssuer(invitation))
            return null;

        invitations.Add(invitation);
        return invitation;
    }

    internal bool IsCurrentInvitationIssuer(OccupancyInvitation invite)
    {
        if (IsManager(invite.IssuerId))
            return true;

        // At PostgreSQL precision a tie cannot prove the invitation followed the departure.
        var created = invite.CreatedAt.UtcTicks / TimeSpan.TicksPerMicrosecond;
        return invite.IssuerId == PrimaryTenantUserId && !appendices.Any(x =>
            x.Status == AppendixStatus.Applied && x.Changes.Transfer is not null &&
            x.BeforeTenant == invite.IssuerId && TransferStart(x).UtcTicks / TimeSpan.TicksPerMicrosecond >= created);
    }

    private static DateTimeOffset TransferStart(ContractAppendix appendix)
    {
        var effective = new DateTimeOffset(appendix.EffectiveDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        return appendix.Signatures.Select(x => x.SignedAt).Append(effective).Max();
    }

    internal OccupancyInvitation? FindInvitation(Guid id) => invitations.Find(x => x.Id == id);
    internal ContractOccupant? FindOccupant(Guid id) => occupants.Find(x => x.Id == id);

    internal bool HasDueTransfer(DateTimeOffset now)
    {
        var today = LocalDate(now);
        // A delayed final file cannot extend the outgoing tenant's invitation rights.
        return Appendices.Any(x => (x.Status is AppendixStatus.Signed or AppendixStatus.AwaitingDocument) &&
            x.Changes.Transfer is not null && x.EffectiveDate <= today);
    }

    internal ContractOccupant? ConfirmOccupant(OccupancyInvitation invite, DateTimeOffset now)
    {
        if (!IsCurrentInvitationIssuer(invite) || HasDueTransfer(now))
            return null;

        var related = occupants.Where(x => x.Overlaps(invite.MoveInDate, Terms.EndDate)).ToArray();
        if (related.Any(x => x.UserId == invite.UserId) ||
            BillingTerms(invite.MoveInDate, Terms.EndDate).Any(slice => slice.BillToUserId == invite.UserId ||
                !Fits(related, slice.Start, slice.EndExclusive, slice.OccupantCount - 1, adding: true)))
        {
            return null;
        }

        var occupant = new ContractOccupant(invite.Id, RentalRequestId, invite.UserId, invite.MoveInDate, null, now);
        if (!FitsSignedChanges(occupant))
        {
            return null;
        }

        occupants.Add(occupant);
        return occupant;
    }

    // Only block a confirmation that would invalidate a change the existing stays allow.
    // Both projections keep the real stays open until the effective day.
    private bool FitsSignedChanges(ContractOccupant candidate)
    {
        List<ContractOccupant> existing = [.. occupants];
        List<ContractOccupant> proposed = [.. occupants, candidate];
        var terms = Terms;
        var tenant = PrimaryTenantUserId;
        foreach (var change in Appendices.Where(x => x.Status == AppendixStatus.Signed))
        {
            // ApplyDueAsync marks stale changes as conflicts and continues with unchanged terms.
            if (HasLaterAppliedTerms(change.EffectiveDate) || !change.Matches(terms, tenant) ||
                !change.SignedInTime(terms.EndDate))
                continue;

            var next = change.MergeInto(terms);
            if (!ContractAppendix.CanTakeEffect(change.EffectiveDate, terms, next))
                continue;

            var endIds = change.Changes.EndOccupantIds!;
            // An earlier change may already have closed a stay named by this one.
            // TryChangeOccupants only closes stays after all its checks pass.
            if (!TryChangeOccupants(existing, change.EffectiveDate, next.OccupantCount,
                change.AfterTenant, next.EndDate, endIds))
                continue;
            if (!TryChangeOccupants(proposed, change.EffectiveDate, next.OccupantCount,
                change.AfterTenant, next.EndDate, endIds))
                return false;

            terms = next;
            tenant = change.AfterTenant;
        }

        return true;
    }

    internal bool CanEndOccupants(DateOnly effective, IReadOnlyList<Guid> endIds) =>
        CanEndOccupants(occupants, effective, endIds);

    private static bool CanEndOccupants(List<ContractOccupant> stays, DateOnly effective, IReadOnlyList<Guid> endIds) =>
        endIds.All(id => id != Guid.Empty && stays.Find(x => x.Id == id) is { } stay &&
            stay.MoveInDate < effective && (stay.MoveOutDate is null || stay.MoveOutDate > effective));

    internal bool TryChangeOccupants(DateOnly effective, int total, Guid primary, DateOnly newEnd, IReadOnlyList<Guid> endIds) =>
        TryChangeOccupants(occupants, effective, total, primary, newEnd, endIds);

    private static bool TryChangeOccupants(List<ContractOccupant> stays, DateOnly effective, int total,
        Guid primary, DateOnly newEnd, IReadOnlyList<Guid> endIds)
    {
        if (stays.Any(x => x.MoveInDate >= newEnd) || !CanEndOccupants(stays, effective, endIds))
        {
            return false;
        }

        var ending = stays.Where(x => x.MoveInDate < effective &&
            (x.MoveOutDate is null || x.MoveOutDate > effective) &&
            (endIds.Contains(x.Id) || x.UserId == primary)).Select(x => x.Id).ToHashSet();
        var retained = stays.Where(x => !ending.Contains(x.Id) && x.Overlaps(effective, newEnd)).ToArray();
        if (retained.Any(x => x.UserId == primary) || !Fits(retained, effective, newEnd, total - 1, adding: false))
        {
            return false;
        }

        CloseOccupancy(stays, effective, o => ending.Contains(o.Id));
        return true;
    }

    internal void CloseOccupancy(DateOnly date, Func<ContractOccupant, bool> shouldClose) =>
        CloseOccupancy(occupants, date, shouldClose);

    private static void CloseOccupancy(List<ContractOccupant> stays, DateOnly date, Func<ContractOccupant, bool> shouldClose)
    {
        for (var i = 0; i < stays.Count; i++)
        {
            var occupant = stays[i];
            if (shouldClose(occupant) && occupant.MoveInDate < date &&
                (occupant.MoveOutDate is null || occupant.MoveOutDate > date))
            {
                stays[i] = occupant with { MoveOutDate = date };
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
