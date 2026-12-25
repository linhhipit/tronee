using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record SetPublicationRequest(bool? Published);

internal sealed class PropertyPublication(TroneeDbContext db, PropertyApplications applications,
    PropertyListingMedia media, TimeProvider clock)
{
    public async Task<IResult> SetPropertyPublicationAsync(PropertyActor actor, Guid propertyId,
        SetPublicationRequest input, CancellationToken token)
    {
        if (input.Published is not { } publish)
            return PropertyEndpoints.Invalid("property_invalid_publication", "Vui lòng chọn trạng thái công khai hợp lệ.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        if (!publish)
        {
            if (property.Status is PropertyStatus.Pending or PropertyStatus.Rejected)
                return PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt nên chưa thể thay đổi trạng thái công khai.");
            if (property.Status == PropertyStatus.Hidden)
                return Results.Ok(ProjectPropertyStatus(property));

            var hideOutcome = PropertyVisibility.SetPropertyPublication(actor, propertyId, property.Visibility(),
                publish: false, publicationRequirementsMet: false, out var hidden);
            if (hideOutcome != VisibilityChange.Applied)
                return PropertyEndpoints.Conflict("property_state_conflict", "Không thể ẩn tài sản ở trạng thái hiện tại.");

            property.Status = hidden.Status;
            property.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Results.Ok(ProjectPropertyStatus(property));
        }

        var hasPolicy = await db.Set<PropertyPolicyRow>().AnyAsync(row => row.RentalPropertyId == propertyId, token);
        var hasCover = await db.Set<ListingMediaRow>().AnyAsync(row =>
            row.RentalPropertyId == propertyId && row.MediaType == ListingMediaType.Image && row.IsCover, token);
        var gate = ListingPublicationPolicy.CanPublishProperty(property.Status, hasPolicy, hasCover,
            property.Type.RentalMode == "WholeProperty", property.MonthlyRent);
        if (gate != PropertyPublicationGate.Allowed)
            return PropertyGateError(gate);

        var outcome = PropertyVisibility.SetPropertyPublication(actor, propertyId, property.Visibility(),
            publish: true, publicationRequirementsMet: true, out var published);
        if (outcome != VisibilityChange.Applied)
            return PropertyEndpoints.Conflict("property_state_conflict", "Trạng thái hiện tại của tài sản không cho phép công khai.");

        property.Status = published.Status;
        property.UpdatedAt = clock.GetUtcNow();
        property.PublishedAt = property.UpdatedAt;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(ProjectPropertyStatus(property));
    }

    public async Task<IResult> SetRoomPublicationAsync(PropertyActor actor, Guid propertyId, Guid roomId,
        SetPublicationRequest input, CancellationToken token)
    {
        if (input.Published is not { } publish)
            return PropertyEndpoints.Invalid("room_invalid_publication", "Vui lòng chọn trạng thái công khai hợp lệ.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null || property.Type.RentalMode != "ByRoom")
            return PropertyEndpoints.NotFound();

        var room = await db.Set<RoomRow>().Include(row => row.PriceTiers).SingleOrDefaultAsync(row =>
            row.Id == roomId && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        if (!publish)
        {
            if (!room.IsPublished)
                return Results.Ok(ProjectRoomStatus(room, await ShownStatusAsync(room, token)));

            var hideOutcome = PropertyVisibility.SetRoomPublication(actor, propertyId, roomId, property.Visibility(),
                room.Visibility(), publish: false, requirementsMet: false, out var hidden);
            if (hideOutcome != VisibilityChange.Applied)
                return PropertyEndpoints.Conflict("room_state_conflict", "Trạng thái hiện tại của phòng không cho phép ẩn.");

            room.IsPublished = hidden.IsPublished;
            room.UpdatedAt = clock.GetUtcNow();
            var hiddenStatus = await ShownStatusAsync(room, token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return Results.Ok(ProjectRoomStatus(room, hiddenStatus));
        }

        var hasPolicy = await db.Set<PropertyPolicyRow>().AnyAsync(row => row.RentalPropertyId == propertyId, token);
        var hasRoomCover = await db.Set<ListingMediaRow>().AnyAsync(row =>
            row.RoomId == roomId && row.MediaType == ListingMediaType.Image && row.IsCover, token);
        var tiers = room.PriceTiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent)).ToArray();
        var gate = ListingPublicationPolicy.CanPublishRoom(property.Status, room.Status, hasPolicy, hasRoomCover,
            room.PricingMode, room.MaxOccupants, room.MonthlyRent, tiers);
        if (gate != RoomPublicationGate.Allowed)
            return RoomGateError(gate);

        var outcome = PropertyVisibility.SetRoomPublication(actor, propertyId, roomId, property.Visibility(),
            room.Visibility(), publish: true, requirementsMet: true, out var published);
        if (outcome != VisibilityChange.Applied)
            return PropertyEndpoints.Conflict("room_state_conflict", "Trạng thái hiện tại của phòng không cho phép công khai.");

        room.UpdatedAt = clock.GetUtcNow();
        if (!room.IsPublished)
            room.PublishedAt = room.UpdatedAt;
        room.IsPublished = published.IsPublished;
        var status = await ShownStatusAsync(room, token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(ProjectRoomStatus(room, status));
    }

    public async Task<IResult> GetPublicPropertyAsync(Guid id, CancellationToken token)
    {
        if (id == Guid.Empty)
            return PropertyEndpoints.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var property = await db.Set<PropertyRow>().AsNoTracking().Include(row => row.Type)
            .SingleOrDefaultAsync(row => row.Id == id && row.DeletedAt == null, token);
        if (property is null || !PropertyVisibility.GetPropertyAccess(default, id, property.Visibility()).CanView)
            return PropertyEndpoints.NotFound();

        var hasPolicy = await db.Set<PropertyPolicyRow>().AsNoTracking()
            .AnyAsync(row => row.RentalPropertyId == id, token);
        var galleryRows = await db.Set<ListingMediaRow>().AsNoTracking()
            .Where(row => row.RentalPropertyId == id)
            .OrderBy(row => row.Id)
            .ToListAsync(token);
        var hasCover = galleryRows.Any(row => row.MediaType == ListingMediaType.Image && row.IsCover);
        if (!ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasPolicy, hasCover,
                property.Type.RentalMode == "WholeProperty", property.MonthlyRent))
        {
            return PropertyEndpoints.NotFound();
        }

        var ward = await db.Set<WardRow>().AsNoTracking().Include(row => row.Province)
            .SingleOrDefaultAsync(row => row.Code == property.WardCode, token);
        var candidateRooms = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
            .Where(row => row.RentalPropertyId == id && row.DeletedAt == null && row.IsPublished)
            .OrderBy(row => row.RoomNumber).ThenBy(row => row.Id)
            .ToListAsync(token);
        var roomIds = candidateRooms.Select(room => room.Id).ToArray();
        var roomCoverRows = roomIds.Length == 0
            ? new Dictionary<Guid, ListingMediaRow>()
            : await db.Set<ListingMediaRow>().AsNoTracking()
                .Where(row => row.RoomId != null && roomIds.Contains(row.RoomId.Value) &&
                    row.MediaType == ListingMediaType.Image && row.IsCover)
                .ToDictionaryAsync(row => row.RoomId!.Value, token);

        var whole = property.Type.RentalMode == "WholeProperty";
        var held = await ListingHolds.FindAsync(db, clock.GetUtcNow(), roomIds, whole ? [id] : [], token);
        var gallery = await media.ProjectItemsAsync(galleryRows, token);
        var rooms = new List<object>(candidateRooms.Count);
        foreach (var room in candidateRooms)
        {
            var tiers = room.PriceTiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent)).ToArray();
            if (!roomCoverRows.TryGetValue(room.Id, out var coverRow) ||
                !ListingPublicationPolicy.MeetsPublicRoomRequirements(room.Status, hasPolicy, hasRoomCoverImage: true,
                    room.PricingMode, room.MaxOccupants, room.MonthlyRent, tiers))
            {
                continue;
            }

            var cover = await media.ProjectItemAsync(coverRow, token);
            rooms.Add(new
            {
                room.Id,
                room.RoomNumber,
                room.Floor,
                room.AreaM2,
                room.MaxOccupants,
                Status = ListingHolds.Status(room.Status, held.Contains(room.Id)).ToString(),
                PricingMode = room.PricingMode.ToString(),
                room.MonthlyRent,
                PriceTiers = room.PriceTiers.OrderBy(tier => tier.OccupantCount)
                    .Select(tier => new { tier.OccupantCount, tier.MonthlyRent }),
                Cover = cover
            });
        }

        return Results.Ok(new
        {
            property.Id,
            property.PropertyTypeCode,
            property.Type.RentalMode,
            property.Name,
            property.Description,
            property.RulesText,
            property.AddressLine,
            property.WardCode,
            WardName = ward?.Name,
            ProvinceCode = ward?.ProvinceCode,
            ProvinceName = ward?.Province.Name,
            property.Latitude,
            property.Longitude,
            Status = property.Status.ToString(),
            // Status above is the publication state. A property rented by room has a rental status on each room instead.
            RentalStatus = whole ? ListingHolds.Status(RoomStatus.Available, held.Contains(id)).ToString() : null,
            property.MonthlyRent,
            Cover = gallery.FirstOrDefault(item => item.IsCover),
            Media = gallery,
            Rooms = rooms,
            Amenities = await PropertyAmenities.ReadPublicPropertyAsync(db, id, token)
        });
    }

    public async Task<IResult> GetPublicRoomAsync(Guid propertyId, Guid roomId, CancellationToken token)
    {
        if (propertyId == Guid.Empty || roomId == Guid.Empty)
            return PropertyEndpoints.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var property = await db.Set<PropertyRow>().AsNoTracking().Include(row => row.Type)
            .SingleOrDefaultAsync(row => row.Id == propertyId && row.DeletedAt == null, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        var room = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
            .SingleOrDefaultAsync(row => row.Id == roomId && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);
        if (room is null || !PropertyVisibility.GetRoomAccess(default, propertyId, roomId, property.Visibility(), room.Visibility()).CanView)
            return PropertyEndpoints.NotFound();

        var hasPolicy = await db.Set<PropertyPolicyRow>().AsNoTracking()
            .AnyAsync(row => row.RentalPropertyId == propertyId, token);
        var hasPropertyCover = await db.Set<ListingMediaRow>().AsNoTracking().AnyAsync(row =>
            row.RentalPropertyId == propertyId && row.MediaType == ListingMediaType.Image && row.IsCover, token);
        if (!ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasPolicy, hasPropertyCover,
                property.Type.RentalMode == "WholeProperty", property.MonthlyRent))
        {
            return PropertyEndpoints.NotFound();
        }

        var galleryRows = await db.Set<ListingMediaRow>().AsNoTracking()
            .Where(row => row.RoomId == roomId)
            .OrderBy(row => row.Id)
            .ToListAsync(token);
        var hasRoomCover = galleryRows.Any(row => row.MediaType == ListingMediaType.Image && row.IsCover);
        var tiers = room.PriceTiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent)).ToArray();
        if (!ListingPublicationPolicy.MeetsPublicRoomRequirements(room.Status, hasPolicy, hasRoomCover,
                room.PricingMode, room.MaxOccupants, room.MonthlyRent, tiers))
        {
            return PropertyEndpoints.NotFound();
        }

        var held = await ListingHolds.FindAsync(db, clock.GetUtcNow(), [roomId], [], token);
        var amenities = await PropertyAmenities.ReadPublicRoomAsync(db, propertyId, roomId, token);
        var gallery = await media.ProjectItemsAsync(galleryRows, token);

        return Results.Ok(new
        {
            room.Id,
            room.RentalPropertyId,
            room.RoomNumber,
            room.Floor,
            room.AreaM2,
            room.MaxOccupants,
            Status = ListingHolds.Status(room.Status, held.Contains(roomId)).ToString(),
            PricingMode = room.PricingMode.ToString(),
            room.MonthlyRent,
            PriceTiers = room.PriceTiers.OrderBy(tier => tier.OccupantCount)
                .Select(tier => new { tier.OccupantCount, tier.MonthlyRent }),
            Cover = gallery.FirstOrDefault(item => item.IsCover),
            Media = gallery,
            SharedAmenities = amenities.Shared,
            PrivateAmenities = amenities.Private
        });
    }

    private static object ProjectPropertyStatus(PropertyRow property) => new
    {
        property.Id,
        Status = property.Status.ToString(),
        property.UpdatedAt
    };

    private Task<RoomStatus> ShownStatusAsync(RoomRow room, CancellationToken token) =>
        ListingHolds.RoomStatusAsync(db, clock.GetUtcNow(), room, token);

    private static object ProjectRoomStatus(RoomRow room, RoomStatus shown) => new
    {
        room.Id,
        room.RentalPropertyId,
        Status = shown.ToString(),
        room.IsPublished,
        room.UpdatedAt
    };

    private static IResult PropertyGateError(PropertyPublicationGate gate) => gate switch
    {
        PropertyPublicationGate.NotApproved =>
            PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt nên chưa thể công khai."),
        PropertyPublicationGate.AlreadyPublished =>
            PropertyEndpoints.Conflict("property_state_conflict", "Tài sản hiện đã ở trạng thái công khai."),
        PropertyPublicationGate.RentalPolicyRequired =>
            PropertyEndpoints.Conflict("property_rental_policy_required", "Vui lòng cấu hình chính sách cho thuê trước khi công khai tài sản."),
        PropertyPublicationGate.CoverRequired =>
            PropertyEndpoints.Conflict("property_cover_required", "Vui lòng thêm ảnh bìa cho tài sản trước khi công khai."),
        PropertyPublicationGate.WholePropertyRentRequired =>
            PropertyEndpoints.Conflict("property_rent_required", "Nhà nguyên căn cần có giá thuê tháng hợp lệ trước khi công khai."),
        _ => PropertyEndpoints.Conflict("property_state_conflict", "Tài sản chưa đủ điều kiện để công khai.")
    };

    private static IResult RoomGateError(RoomPublicationGate gate) => gate switch
    {
        RoomPublicationGate.ParentPropertyNotPublished =>
            PropertyEndpoints.Conflict("room_parent_property_not_published", "Tài sản cha phải được công khai trước khi công khai phòng."),
        RoomPublicationGate.RentalPolicyRequired =>
            PropertyEndpoints.Conflict("room_rental_policy_required", "Vui lòng cấu hình chính sách cho thuê cho tài sản trước khi công khai phòng."),
        RoomPublicationGate.CoverRequired =>
            PropertyEndpoints.Conflict("room_cover_required", "Vui lòng thêm ảnh bìa cho phòng trước khi công khai."),
        RoomPublicationGate.ValidPriceRequired =>
            PropertyEndpoints.Conflict("room_price_required", "Vui lòng nhập đầy đủ giá thuê hợp lệ cho phòng trước khi công khai."),
        _ => PropertyEndpoints.Conflict("room_state_conflict", "Trạng thái hiện tại của phòng không cho phép công khai.")
    };
}
