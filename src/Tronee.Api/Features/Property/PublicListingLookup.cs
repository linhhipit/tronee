using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

/// <summary>A property or room that anyone can open now. The owner is for server decisions and must not reach a response.</summary>
internal sealed record PublicListing(Guid PropertyId, Guid? RoomId, Guid OwnerUserId, string PropertyName,
    string? RoomNumber, decimal? LowestRent, bool HasRentTiers);

/// <summary>Lets other features ask which properties and rooms are public, by the rules of the public listing pages.</summary>
internal sealed class PublicListingLookup(TroneeDbContext db)
{
    /// <summary>Returns the public ones, keyed by the requested property or room ID. A missing key means not available.</summary>
    public async Task<IReadOnlyDictionary<Guid, PublicListing>> FindAsync(IReadOnlyCollection<Guid> propertyIds,
        IReadOnlyCollection<Guid> roomIds, CancellationToken token)
    {
        var found = new Dictionary<Guid, PublicListing>();
        if (propertyIds.Count == 0 && roomIds.Count == 0)
            return found;

        var rooms = roomIds.Count == 0 ? [] : await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
            .Where(row => roomIds.Contains(row.Id) && row.DeletedAt == null).ToListAsync(token);
        var parents = propertyIds.Concat(rooms.Select(room => room.RentalPropertyId)).Distinct().ToArray();
        var properties = await db.Set<PropertyRow>().AsNoTracking().Include(row => row.Type)
            .Where(row => parents.Contains(row.Id) && row.DeletedAt == null).ToDictionaryAsync(row => row.Id, token);
        var withPolicy = (await db.Set<PropertyPolicyRow>().AsNoTracking()
            .Where(row => parents.Contains(row.RentalPropertyId)).Select(row => row.RentalPropertyId)
            .ToListAsync(token)).ToHashSet();
        var withCover = (await db.Set<ListingMediaRow>().AsNoTracking()
            .Where(row => row.IsCover && row.MediaType == ListingMediaType.Image &&
                (row.RentalPropertyId != null && parents.Contains(row.RentalPropertyId.Value) ||
                 row.RoomId != null && roomIds.Contains(row.RoomId.Value)))
            .Select(row => row.RentalPropertyId ?? row.RoomId!.Value).ToListAsync(token)).ToHashSet();

        foreach (var id in propertyIds)
        {
            if (properties.TryGetValue(id, out var property) && IsPublic(property))
                found[id] = new(id, null, property.OwnerUserId, property.Name, null, property.MonthlyRent, false);
        }

        foreach (var room in rooms)
        {
            var tiers = room.PriceTiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent)).ToArray();
            if (properties.TryGetValue(room.RentalPropertyId, out var property) && IsPublic(property) &&
                PropertyVisibility.GetRoomAccess(default, property.Id, room.Id, property.Visibility(), room.Visibility()).CanView &&
                ListingPublicationPolicy.MeetsPublicRoomRequirements(room.Status, hasRentalPolicy: true,
                    withCover.Contains(room.Id), room.PricingMode, room.MaxOccupants, room.MonthlyRent, tiers))
            {
                found[room.Id] = new(property.Id, room.Id, property.OwnerUserId, property.Name, room.RoomNumber,
                    room.MonthlyRent ?? tiers.Min(tier => tier.MonthlyRent),
                    tiers.Select(tier => tier.MonthlyRent).Distinct().Count() > 1);
            }
        }

        return found;

        bool IsPublic(PropertyRow property) =>
            PropertyVisibility.GetPropertyAccess(default, property.Id, property.Visibility()).CanView &&
            ListingPublicationPolicy.MeetsPublicPropertyRequirements(withPolicy.Contains(property.Id),
                withCover.Contains(property.Id), property.Type.RentalMode == "WholeProperty", property.MonthlyRent);
    }
}
