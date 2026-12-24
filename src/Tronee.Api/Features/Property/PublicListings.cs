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

internal sealed class PublicListings(TroneeDbContext db, PropertyListingMedia media)
{
    public async Task<IResult> SearchAsync(PublicListingParameters input, CancellationToken token)
    {
        if (!PublicListingFilter.TryParse(input, out var filter))
            return PropertyEndpoints.Invalid("listing_invalid_filter", "Bộ lọc tìm phòng không hợp lệ. Vui lòng kiểm tra lại.");

        // One snapshot for the page, its total and its covers.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var matches = Rooms(filter).Concat(WholeProperties(filter));
        var total = await matches.CountAsync(token);
        Match[] page = total <= filter.Offset ? [] : await matches
            .OrderByDescending(match => match.PublishedAt).ThenBy(match => match.Id)
            .Skip(filter.Offset).Take(filter.Limit).ToArrayAsync(token);
        return Results.Ok(new PublicListingPage(await ProjectAsync(page, filter, token), total, filter.Offset, filter.Limit));
    }

    // Separate queries for the two pricing modes let PostgreSQL join the tiers instead of probing them for each room.
    private IQueryable<Match> Rooms(PublicListingFilter filter)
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

        return Matching(fixedRent, filter).Concat(Matching(tiered, filter));
    }

    private IQueryable<Match> Matching(IQueryable<RoomRow> rooms, PublicListingFilter filter)
    {
        if (filter.AvailableOnly)
            rooms = rooms.Where(room => room.Status == RoomStatus.Available);
        if (filter.Occupants is { } occupants)
            rooms = rooms.Where(room => room.MaxOccupants >= occupants);
        return from room in rooms
               join property in InArea(PublicProperties(), filter) on room.RentalPropertyId equals property.Id
               select new Match { Id = room.Id, IsRoom = true, PublishedAt = room.PublishedAt ?? room.CreatedAt };
    }

    // A whole property has neither an operational status nor a capacity, so those two filters never exclude it.
    private IQueryable<Match> WholeProperties(PublicListingFilter filter)
    {
        var properties = InArea(PublicProperties(), filter).Where(property => property.Type.RentalMode == "WholeProperty");
        if (filter.MaxRent is { } maxRent)
            properties = properties.Where(property => property.MonthlyRent <= maxRent);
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
    private IQueryable<RoomRow> TieredRooms() => ShownRooms().Where(room =>
        room.PricingMode == RoomDraftCreation.PricingMode.ByOccupancy && room.MonthlyRent == null &&
        room.PriceTiers.Count == room.MaxOccupants && !room.PriceTiers.Any(tier => tier.OccupantCount > room.MaxOccupants));

    private IQueryable<RoomRow> ShownRooms() => db.Set<RoomRow>().AsNoTracking().Where(room =>
        room.DeletedAt == null && room.IsPublished &&
        db.Set<ListingMediaRow>().Any(cover => cover.RoomId == room.Id && cover.IsCover &&
            cover.MediaType == ListingMediaType.Image));

    private async Task<PublicListingItem[]> ProjectAsync(Match[] page, PublicListingFilter filter, CancellationToken token)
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
                room?.AreaM2, room?.Floor, room?.MaxOccupants, (room?.Status ?? RoomStatus.Available).ToString(),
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
