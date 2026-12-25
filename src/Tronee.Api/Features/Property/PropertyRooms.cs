using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record RoomPriceRequest(int OccupantCount, decimal MonthlyRent);
internal sealed record SaveRoomRequest(string? RoomNumber, int? Floor, decimal? AreaM2, int? MaxOccupants,
    string? PricingMode, decimal? MonthlyRent, IReadOnlyList<RoomPriceRequest>? PriceTiers);
internal sealed record SaveRoomPricingRequest(decimal? MonthlyRent, IReadOnlyList<RoomPriceRequest>? PriceTiers);

internal sealed class PropertyRooms(TroneeDbContext db, PropertyApplications applications, TimeProvider clock)
{
    public async Task<IResult> SaveDraftAsync(PropertyActor actor, Guid propertyId, Guid? roomId, SaveRoomRequest input,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();
        var room = roomId is { } id ? await LoadRoomAsync(propertyId, id, token) : null;
        if (roomId.HasValue && room is null)
            return PropertyEndpoints.NotFound();
        if (room is not null && (room.IsPublished || room.Status != RoomStatus.Available))
            return PropertyEndpoints.Conflict("room_state_conflict", "Chỉ có thể sửa thông tin nháp của phòng trống đang ẩn.");
        // The stored status never becomes Occupied. Signing a contract waits for the property lock taken above.
        if (room is not null && await ShownStatusAsync(room, token) == RoomStatus.Occupied)
            return PropertyEndpoints.Conflict("room_state_conflict", "Phòng đang có hợp đồng thuê nên chưa thể sửa thông tin.");

        var pricing = input.PricingMode switch
        {
            "Fixed" => RoomDraftCreation.PricingMode.Fixed,
            "ByOccupancy" => RoomDraftCreation.PricingMode.ByOccupancy,
            _ => default
        };
        var existingNumbers = await db.Set<RoomRow>().Where(row =>
                row.RentalPropertyId == propertyId && row.DeletedAt == null && (roomId == null || row.Id != roomId))
            .Select(row => new RoomDraftCreation.ExistingRoomNumber(row.RentalPropertyId, row.RoomNumber, row.DeletedAt))
            .ToListAsync(token);
        var result = RoomDraftCreation.Evaluate(actor, propertyId,
            new(property.Id, property.OwnerUserId, property.Type.RentalMode == "ByRoom", property.Status, property.DeletedAt),
            new(input.RoomNumber, input.Floor ?? 0, input.AreaM2 ?? 0, input.MaxOccupants ?? 0, pricing), existingNumbers);
        if (result.Outcome == RoomDraftCreation.Outcome.NumberAlreadyInUse)
            return RoomNumberConflict();
        if (result.Outcome == RoomDraftCreation.Outcome.PropertyIneligible)
            return PropertyEndpoints.Conflict("room_property_ineligible", "Tài sản chưa đủ điều kiện để tạo phòng.");
        if (result.Draft is not { } draft || input.Floor is null)
            return PropertyEndpoints.Invalid("room_invalid_draft", "Vui lòng kiểm tra số phòng, tầng, diện tích, số người và cách tính giá.");

        var tiers = input.PriceTiers ?? [];
        var validPrices = pricing == RoomDraftCreation.PricingMode.Fixed
            ? tiers.Count == 0 && (input.MonthlyRent is null || PropertySubmission.IsRent(input.MonthlyRent))
            : input.MonthlyRent is null && tiers.All(tier => tier is not null && tier.OccupantCount > 0 &&
                tier.OccupantCount <= draft.MaxOccupants && PropertySubmission.IsRent(tier.MonthlyRent)) &&
                tiers.Select(tier => tier.OccupantCount).Distinct().Count() == tiers.Count;
        if (!validPrices)
            return PropertyEndpoints.Invalid("room_invalid_price", "Giá thuê chưa hợp lệ với cách tính giá đã chọn.");

        var now = clock.GetUtcNow();
        if (room is null)
        {
            room = new() { Id = Guid.NewGuid(), RentalPropertyId = propertyId, Status = draft.Status, IsPublished = draft.IsPublished, CreatedAt = now };
            db.Add(room);
        }

        room.RoomNumber = draft.Number;
        room.Floor = draft.Floor;
        room.AreaM2 = draft.AreaM2;
        room.MaxOccupants = draft.MaxOccupants;
        room.PricingMode = draft.PricingMode;
        room.MonthlyRent = input.MonthlyRent;
        room.UpdatedAt = now;
        ApplyPriceTiers(room, tiers);
        var shown = await ShownStatusAsync(room, token);
        try
        {
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Rooms_ActiveNumber" })
        {
            return RoomNumberConflict();
        }

        return roomId is null ? Results.Created($"/api/properties/{propertyId}/rooms/{room.Id}", Project(room, shown)) : Results.Ok(Project(room, shown));
    }

    public async Task<IResult> SavePricingAsync(PropertyActor actor, Guid propertyId, Guid roomId,
        SaveRoomPricingRequest input, CancellationToken token)
    {
        var tiers = input.PriceTiers ?? [];
        if (tiers.Any(tier => tier is null))
            return PropertyEndpoints.Invalid("room_invalid_price", "Giá thuê chưa hợp lệ với cách tính giá đã chọn.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null || property.Type.RentalMode != "ByRoom")
            return PropertyEndpoints.NotFound();

        if (property.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
            return PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt.");

        var room = await LoadRoomAsync(propertyId, roomId, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var tierTuples = tiers.Select(tier => (tier.OccupantCount, tier.MonthlyRent)).ToArray();
        var outcome = ListingPublicationPolicy.EvaluateRoomPricingUpdate(
            room.PricingMode, room.MaxOccupants, room.IsPublished, input.MonthlyRent, tierTuples);
        if (outcome == RoomPricingUpdateOutcome.InvalidPrice)
            return PropertyEndpoints.Invalid("room_invalid_price", "Giá thuê chưa hợp lệ với cách tính giá đã chọn.");
        if (outcome == RoomPricingUpdateOutcome.PublishedPriceRequired)
            return PropertyEndpoints.Conflict("room_price_required",
                "Phòng đang hiển thị công khai phải có giá thuê hoặc đủ bậc giá hợp lệ.");

        room.MonthlyRent = input.MonthlyRent;
        room.UpdatedAt = clock.GetUtcNow();
        ApplyPriceTiers(room, tiers);
        var shown = await ShownStatusAsync(room, token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(Project(room, shown));
    }

    private static void ApplyPriceTiers(RoomRow room, IReadOnlyList<RoomPriceRequest> tiers)
    {
        var requested = tiers.ToDictionary(tier => tier.OccupantCount);
        foreach (var existing in room.PriceTiers.ToArray())
        {
            if (requested.Remove(existing.OccupantCount, out var matching))
                existing.MonthlyRent = matching.MonthlyRent;
            else
                room.PriceTiers.Remove(existing);
        }
        foreach (var tier in requested.Values)
            room.PriceTiers.Add(new() { RoomId = room.Id, OccupantCount = tier.OccupantCount, MonthlyRent = tier.MonthlyRent });
    }

    public async Task<IResult> GetOwnedRoomAsync(PropertyActor actor, Guid propertyId, Guid id, CancellationToken token)
    {
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token);
        var room = property is null ? null : await LoadRoomAsync(propertyId, id, token);
        return room is null ? PropertyEndpoints.NotFound() : Results.Ok(Project(room, await ShownStatusAsync(room, token)));
    }

    /// <summary>Every room that is not deleted, hidden rooms included.</summary>
    public async Task<IResult> ListOwnedRoomsAsync(PropertyActor actor, Guid propertyId, CancellationToken token)
    {
        if (await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token) is null)
            return PropertyEndpoints.NotFound();
        var rooms = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
            .Where(row => row.RentalPropertyId == propertyId && row.DeletedAt == null)
            .OrderBy(row => row.RoomNumber).ThenBy(row => row.Id).ToListAsync(token);
        var held = await ListingHolds.FindAsync(db, clock.GetUtcNow(), [.. rooms.Select(room => room.Id)], [], token);
        return Results.Ok(rooms.Select(room => Project(room, ListingHolds.Status(room.Status, held, room.Id))));
    }

    private Task<RoomRow?> LoadRoomAsync(Guid propertyId, Guid id, CancellationToken token) =>
        db.Set<RoomRow>().Include(row => row.PriceTiers).SingleOrDefaultAsync(row =>
            row.Id == id && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);

    private Task<RoomStatus> ShownStatusAsync(RoomRow room, CancellationToken token) =>
        ListingHolds.RoomStatusAsync(db, clock.GetUtcNow(), room, token);

    private static IResult RoomNumberConflict() =>
        PropertyEndpoints.Conflict("room_duplicate_number", "Số phòng đã được sử dụng trong tài sản này.");

    private static object Project(RoomRow row, RoomStatus shown) => new
    {
        row.Id,
        row.RentalPropertyId,
        row.RoomNumber,
        row.Floor,
        row.AreaM2,
        row.MaxOccupants,
        Status = shown.ToString(),
        row.IsPublished,
        PricingMode = row.PricingMode.ToString(),
        row.MonthlyRent,
        PriceTiers = row.PriceTiers.OrderBy(tier => tier.OccupantCount)
            .Select(tier => new { tier.OccupantCount, tier.MonthlyRent })
    };
}
