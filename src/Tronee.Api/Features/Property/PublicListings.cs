using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record PublicListingPage(IReadOnlyList<PublicListingItem> Items, int Total, int Offset, int Limit);

internal sealed record PublicListingItem(string Kind, Guid PropertyId, Guid? RoomId, string PropertyName, string? RoomNumber,
    string PropertyTypeCode, string ProvinceCode, string ProvinceName, string WardCode, string WardName,
    PublicListingRent Rent, decimal? AreaM2, int? Floor, int? MaxOccupants, string Status, PublicListingCover Cover,
    DateTimeOffset PublishedAt);

internal sealed record PublicListingRent(decimal Amount, int? Occupants, bool IsFrom);

internal sealed record PublicListingCover(Guid Id, string? Url);

/// <summary>A public property rented by room. Its rents and statuses belong to its rooms.</summary>
internal sealed record PublicRoomingHouse(Guid PropertyId, string PropertyName, string PropertyTypeCode, string ProvinceCode,
    string ProvinceName, string WardCode, string WardName, PublicListingCover Cover);

/// <summary>Cards of the places that are public now, by property or room ID. A missing ID means not available.</summary>
internal sealed record PublicListingCards(IReadOnlyDictionary<Guid, PublicListingItem> Listings,
    IReadOnlyDictionary<Guid, PublicRoomingHouse> RoomingHouses);

internal sealed class PublicListings(TroneeDbContext db, PropertyListingMedia media, TimeProvider clock)
{
    public async Task<IResult> SearchAsync(PublicListingParameters input, CancellationToken token)
    {
        if (!PublicListingFilter.TryParse(input, out var filter))
            return PropertyEndpoints.Invalid("listing_invalid_filter", "Bộ lọc tìm phòng không hợp lệ. Vui lòng kiểm tra lại.");

        var now = clock.GetUtcNow();
        // One snapshot for the page, its total, its covers and its holds.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var matches = Rooms(filter, now).Concat(WholeProperties(filter, now));
        var total = await matches.CountAsync(token);
        Match[] page = total <= filter.Offset ? [] : await matches
            .OrderByDescending(match => match.PublishedAt).ThenBy(match => match.Id)
            .Skip(filter.Offset).Take(filter.Limit).ToArrayAsync(token);
        return Results.Ok(new PublicListingPage(await ProjectAsync(page, filter, now, token), total, filter.Offset, filter.Limit));
    }

    /// <summary>Reads the cards of the given places, by the rules of the search. The caller holds the snapshot.</summary>
    public async Task<PublicListingCards> FindAsync(IReadOnlyCollection<Guid> propertyIds, IReadOnlyCollection<Guid> roomIds,
        CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var matches = await Rooms(PublicListingFilter.None, now).Where(match => roomIds.Contains(match.Id))
            .Concat(WholeProperties(PublicListingFilter.None, now).Where(match => propertyIds.Contains(match.Id)))
            .ToArrayAsync(token);
        var items = await ProjectAsync(matches, PublicListingFilter.None, now, token);
        var houses = await (from property in PublicProperties()
                            join ward in db.Set<WardRow>() on property.WardCode equals ward.Code
                            join cover in db.Set<ListingMediaRow>().Where(row => row.IsCover && row.MediaType == ListingMediaType.Image)
                                on property.Id equals cover.RentalPropertyId
                            where propertyIds.Contains(property.Id) && property.Type.RentalMode != "WholeProperty"
                            select new
                            {
                                property.Id,
                                property.Name,
                                property.PropertyTypeCode,
                                ward.ProvinceCode,
                                ProvinceName = ward.Province.Name,
                                WardCode = ward.Code,
                                WardName = ward.Name,
                                Cover = cover
                            }).ToArrayAsync(token);
        var roomingHouses = new Dictionary<Guid, PublicRoomingHouse>(houses.Length);
        foreach (var house in houses)
        {
            var cover = await media.ProjectItemAsync(house.Cover, token);
            roomingHouses[house.Id] = new(house.Id, house.Name, house.PropertyTypeCode, house.ProvinceCode, house.ProvinceName,
                house.WardCode, house.WardName, new(cover.Id, cover.Url));
        }

        return new(items.ToDictionary(item => item.RoomId ?? item.PropertyId), roomingHouses);
    }

    // Separate queries for the two pricing modes let PostgreSQL join the tiers instead of probing them for each room.
    private IQueryable<Match> Rooms(PublicListingFilter filter, DateTimeOffset now)
    {
        var fixedRent = FixedRentRooms();
        var tiered = TieredRooms();
        if (filter.MaxRent is { } maxRent)
        {
            // Without a head count the lowest tier decides, and it fits when any tier fits.
            fixedRent = fixedRent.Where(room => room.MonthlyRent <= maxRent);
            tiered = filter.Occupants is { } tenants
                ? tiered.Where(room => room.PriceTiers.Any(tier => tier.OccupantCount == tenants && tier.MonthlyRent <= maxRent))
                : tiered.Where(room => room.PriceTiers.Any(tier => tier.MonthlyRent <= maxRent));
        }

        return Matching(fixedRent, filter, now).Concat(Matching(tiered, filter, now));
    }

    private IQueryable<Match> Matching(IQueryable<RoomRow> rooms, PublicListingFilter filter, DateTimeOffset now)
    {
        if (filter.AvailableOnly)
        {
            var holds = ListingHolds.Current(db, now);
            rooms = rooms.Where(room => room.Status == RoomStatus.Available && !holds.Any(hold => hold.RoomId == room.Id));
        }
        if (filter.Occupants is { } occupants)
            rooms = rooms.Where(room => room.MaxOccupants >= occupants);
        // Every amenity must belong to this one room, from its own list or from the list of its property.
        // Contains gives PostgreSQL one hashed list per amenity. EXISTS made it run a subquery for each room.
        foreach (var amenity in filter.AmenityIds)
        {
            var own = db.Set<RoomAmenityRow>().Where(link => link.AmenityId == amenity).Select(link => link.RoomId);
            var shared = db.Set<PropertyAmenityRow>().Where(link => link.AmenityId == amenity).Select(link => link.RentalPropertyId);
            rooms = rooms.Where(room => own.Contains(room.Id) || shared.Contains(room.RentalPropertyId));
        }
        return from room in rooms
               join property in InArea(PublicProperties(), filter) on room.RentalPropertyId equals property.Id
               select new Match { Id = room.Id, IsRoom = true, PublishedAt = room.PublishedAt ?? room.CreatedAt };
    }

    // A whole property has no operational status and no capacity: only a hold makes it unavailable, and a head count never excludes it.
    private IQueryable<Match> WholeProperties(PublicListingFilter filter, DateTimeOffset now)
    {
        var properties = InArea(PublicProperties(), filter).Where(property => property.Type.RentalMode == "WholeProperty");
        if (filter.MaxRent is { } maxRent)
            properties = properties.Where(property => property.MonthlyRent <= maxRent);
        if (filter.AmenityIds.Count > 0)
        {
            // One count, not one condition for each amenity: PostgreSQL took too long to plan that many joins.
            var amenities = filter.AmenityIds.ToArray();
            properties = properties.Where(property => db.Set<PropertyAmenityRow>()
                .Count(link => link.RentalPropertyId == property.Id && amenities.Contains(link.AmenityId)) >= amenities.Length);
        }
        if (filter.AvailableOnly)
        {
            var holds = ListingHolds.Current(db, now);
            properties = properties.Where(property => !holds.Any(hold => hold.RentalPropertyId == property.Id));
        }

        return properties.Select(property => new Match
        {
            Id = property.Id,
            IsRoom = false,
            PublishedAt = property.PublishedAt ?? property.CreatedAt
        });
    }

    private IQueryable<PropertyRow> InArea(IQueryable<PropertyRow> properties, PublicListingFilter filter)
    {
        if (filter.WardCode is { } ward)
            properties = properties.Where(property => property.WardCode == ward);
        if (filter.ProvinceCode is { } province)
        {
            properties = properties.Where(property => db.Set<WardRow>()
                .Any(row => row.Code == property.WardCode && row.ProvinceCode == province));
        }

        return properties;
    }

    // The queries below are the SQL form of PropertyVisibility and ListingPublicationPolicy, needed to count and page.
    // T03_SearchListsExactlyWhatThePublicDetailShows compares them with the detail API: change them together.
    private IQueryable<PropertyRow> PublicProperties() => db.Set<PropertyRow>().AsNoTracking().Where(property =>
        property.DeletedAt == null && property.Status == PropertyStatus.Published &&
        db.Set<PropertyPolicyRow>().Any(policy => policy.RentalPropertyId == property.Id) &&
        db.Set<ListingMediaRow>().Any(cover => cover.RentalPropertyId == property.Id && cover.IsCover &&
            cover.MediaType == ListingMediaType.Image) &&
        (property.Type.RentalMode != "WholeProperty" || property.MonthlyRent > 0));

    private IQueryable<RoomRow> FixedRentRooms() => ShownRooms().Where(room =>
        room.PricingMode == RoomDraftCreation.PricingMode.Fixed && room.MonthlyRent > 0 && !room.PriceTiers.Any());

    // The key of RoomPriceTiers keeps head counts distinct, so MaxOccupants tiers within range cover each one.
    // There are never more, but PostgreSQL expects almost no match from "=" and then picks a quadratic join.
    private IQueryable<RoomRow> TieredRooms() => ShownRooms().Where(room =>
        room.PricingMode == RoomDraftCreation.PricingMode.ByOccupancy && room.MonthlyRent == null &&
        room.PriceTiers.Count >= room.MaxOccupants && !room.PriceTiers.Any(tier => tier.OccupantCount > room.MaxOccupants));

    private IQueryable<RoomRow> ShownRooms() => db.Set<RoomRow>().AsNoTracking().Where(room =>
        room.DeletedAt == null && room.IsPublished &&
        db.Set<ListingMediaRow>().Any(cover => cover.RoomId == room.Id && cover.IsCover &&
            cover.MediaType == ListingMediaType.Image));

    private async Task<PublicListingItem[]> ProjectAsync(Match[] page, PublicListingFilter filter, DateTimeOffset now, CancellationToken token)
    {
        if (page.Length == 0)
            return [];

        var roomIds = page.Where(match => match.IsRoom).Select(match => match.Id).ToArray();
        var rooms = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
            .Where(row => roomIds.Contains(row.Id)).ToDictionaryAsync(row => row.Id, token);
        var wholeIds = page.Where(match => !match.IsRoom).Select(match => match.Id).ToArray();
        var propertyIds = rooms.Values.Select(room => room.RentalPropertyId).Concat(wholeIds).Distinct().ToArray();
        var properties = await (from property in db.Set<PropertyRow>().AsNoTracking()
                                join ward in db.Set<WardRow>() on property.WardCode equals ward.Code
                                where propertyIds.Contains(property.Id)
                                select new
                                {
                                    property.Id,
                                    property.Name,
                                    property.PropertyTypeCode,
                                    property.MonthlyRent,
                                    ward.ProvinceCode,
                                    ProvinceName = ward.Province.Name,
                                    WardCode = ward.Code,
                                    WardName = ward.Name
                                }).ToDictionaryAsync(row => row.Id, token);
        var covers = await db.Set<ListingMediaRow>().AsNoTracking()
            .Where(row => row.IsCover && row.MediaType == ListingMediaType.Image &&
                (roomIds.Contains(row.RoomId!.Value) || wholeIds.Contains(row.RentalPropertyId!.Value)))
            .ToDictionaryAsync(row => (row.RoomId ?? row.RentalPropertyId)!.Value, token);
        var held = await ListingHolds.FindAsync(db, now, roomIds, wholeIds, token);

        var items = new PublicListingItem[page.Length];
        for (var index = 0; index < page.Length; index++)
        {
            var match = page[index];
            var room = match.IsRoom ? rooms[match.Id] : null;
            var property = properties[room?.RentalPropertyId ?? match.Id];
            var cover = await media.ProjectItemAsync(covers[match.Id], token);
            items[index] = new(room is null ? "WholeProperty" : "Room", property.Id, room?.Id, property.Name, room?.RoomNumber,
                property.PropertyTypeCode, property.ProvinceCode, property.ProvinceName, property.WardCode, property.WardName,
                room is null ? new(property.MonthlyRent!.Value, null, false) : RoomRent(room, filter.Occupants),
                room?.AreaM2, room?.Floor, room?.MaxOccupants, ListingHolds.Status(room?.Status ?? RoomStatus.Available, held.Contains(match.Id)).ToString(),
                new(cover.Id, cover.Url), match.PublishedAt);
        }

        return items;
    }

    private static PublicListingRent RoomRent(RoomRow room, int? occupants)
    {
        if (room.PricingMode == RoomDraftCreation.PricingMode.Fixed)
            return new(room.MonthlyRent!.Value, null, false);

        if (occupants is { } count)
            return new(room.PriceTiers.Single(tier => tier.OccupantCount == count).MonthlyRent, count, false);

        var lowest = room.PriceTiers.OrderBy(tier => tier.MonthlyRent).ThenBy(tier => tier.OccupantCount).First();
        return new(lowest.MonthlyRent, lowest.OccupantCount, room.PriceTiers.Any(tier => tier.MonthlyRent != lowest.MonthlyRent));
    }

    private sealed class Match
    {
        public Guid Id { get; init; }
        public bool IsRoom { get; init; }
        public DateTimeOffset PublishedAt { get; init; }
    }
}
