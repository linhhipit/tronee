using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;
using RentalOffer = Tronee.Api.Features.Rental.Application.RentalOffer;

namespace Tronee.Api.Features.Rental.Persistence;

/// <summary>A room or a whole property with its current rental settings.</summary>
internal sealed record RentalPlace(PropertyRow Property, RoomRow? Room, PropertyPolicyRow? Policy, bool IsPublic, bool AcceptsRequests)
{
    public int? MaxOccupants => Room?.MaxOccupants;

    /// <summary>One price per occupant count, or a single price without a count when the rent is fixed.</summary>
    public IEnumerable<(int? Occupants, decimal MonthlyRent)> Prices() => Room switch
    {
        { PricingMode: RoomDraftCreation.PricingMode.ByOccupancy } => Room.PriceTiers.OrderBy(tier => tier.OccupantCount)
            .Select(tier => ((int?)tier.OccupantCount, tier.MonthlyRent)),
        _ => (Room is null ? Property.MonthlyRent : Room.MonthlyRent) is { } rent ? [(null, rent)] : []
    };

    public RentalOffer? OfferFor(int occupants) =>
        Prices().Where(price => price.Occupants is null || price.Occupants == occupants)
            .Select(price => Offer(price.MonthlyRent)).FirstOrDefault();

    public RentalOffer? Offer(decimal monthlyRent) => Policy is null ? null : new(monthlyRent, Policy.MinRentalMonths,
        Policy.MaxRentalMonths, Policy.PaymentDay, Property.RulesText, Policy.DepositMode == RentalDepositMode.ByRentMonths
            ? new DepositPolicy.ByRentMonths(Policy.DepositMonths ?? 0)
            : new DepositPolicy.FixedAmount(Policy.DepositAmount ?? 0));
}

internal sealed class RentalPlaces(TroneeDbContext db)
{
    // Hidden and deleted places are returned too, because their landlord can still answer earlier requests.
    public async Task<RentalPlace?> FindAsync(RentalTarget target, CancellationToken token)
    {
        var room = target.RoomId is { } roomId
            ? await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers).SingleOrDefaultAsync(row => row.Id == roomId, token)
            : null;
        if (target.RoomId is not null && room is null)
            return null;

        var propertyId = room?.RentalPropertyId ?? target.Id;
        var property = await db.Set<PropertyRow>().AsNoTracking().Include(row => row.Type)
            .SingleOrDefaultAsync(row => row.Id == propertyId, token);
        if (property is null || property.Type.RentalMode != (room is null ? "WholeProperty" : "ByRoom"))
            return null;

        var policy = await db.Set<PropertyPolicyRow>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.RentalPropertyId == propertyId, token);
        var covers = await db.Set<ListingMediaRow>().AsNoTracking()
            .Where(row => row.IsCover && row.MediaType == ListingMediaType.Image &&
                (row.RentalPropertyId == propertyId || room != null && row.RoomId == target.RoomId))
            .Select(row => row.RoomId).ToListAsync(token);
        var meetsProperty = ListingPublicationPolicy.MeetsPublicPropertyRequirements(policy is not null, covers.Contains(null),
            room is null, property.MonthlyRent);
        if (room is null)
        {
            var visible = meetsProperty && PropertyVisibility.GetPropertyAccess(default, propertyId, property.Visibility()).CanView;
            return new(property, null, policy, visible, visible);
        }

        // The service checks the period against current holds, so the schedule part of the window is already covered.
        var access = PropertyVisibility.GetRoomAccess(new(property.OwnerUserId, PropertyActorRole.Tenant), propertyId, room.Id,
            property.Visibility(), room.Visibility(), new(room.Id, IsFuture: false, ScheduleAllowsRequest: true));
        var meetsRoom = meetsProperty && ListingPublicationPolicy.MeetsPublicRoomRequirements(room.Status, policy is not null,
            covers.Contains(room.Id), room.PricingMode, room.MaxOccupants, room.MonthlyRent,
            [.. room.PriceTiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent))]);
        return new(property, room, policy, meetsRoom && access.CanView, meetsRoom && access.AllowsNewRentalRequest);
    }
}
