using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record RoomPriceRequest(int OccupantCount, decimal MonthlyRent);
internal sealed record SaveRoomRequest(string? RoomNumber, int? Floor, decimal? AreaM2, int? MaxOccupants,
    string? PricingMode, decimal? MonthlyRent, IReadOnlyList<RoomPriceRequest>? PriceTiers);
internal sealed record SetPublicationRequest(bool? Published);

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
        if (room is not null && room.Status != RoomStatus.Hidden)
            return PropertyEndpoints.Conflict("room_state_conflict", "Chỉ có thể sửa thông tin nháp của phòng đang ẩn.");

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
            room = new() { Id = Guid.NewGuid(), RentalPropertyId = propertyId, CreatedAt = now };
            db.Add(room);
        }

        room.RoomNumber = draft.Number;
        room.Floor = draft.Floor;
        room.AreaM2 = draft.AreaM2;
        room.MaxOccupants = draft.MaxOccupants;
        room.PricingMode = draft.PricingMode;
        room.MonthlyRent = input.MonthlyRent;
        room.UpdatedAt = now;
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

        return roomId is null ? Results.Created($"/api/properties/{propertyId}/rooms/{room.Id}", Project(room)) : Results.Ok(Project(room));
    }

    public async Task<IResult> PublishPropertyAsync(PropertyActor actor, Guid id, bool publish, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, id, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();
        var change = PropertyVisibility.SetPropertyPublication(actor, id, property.Visibility(), publish,
            property.Type.RentalMode == "ByRoom" || PropertySubmission.IsRent(property.MonthlyRent), out var updated);
        if (change != VisibilityChange.Applied)
            return VisibilityError(change);
        property.Status = updated.Status;
        property.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(PropertyApplications.Project(property));
    }

    public async Task<IResult> PublishRoomAsync(PropertyActor actor, Guid propertyId, Guid id, bool publish,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        var room = property is null ? null : await LoadRoomAsync(propertyId, id, token);
        if (property is null || room is null)
            return PropertyEndpoints.NotFound();
        var ready = room.PricingMode == RoomDraftCreation.PricingMode.Fixed
            ? PropertySubmission.IsRent(room.MonthlyRent) : room.PriceTiers.Count == room.MaxOccupants;
        var change = PropertyVisibility.SetRoomPublication(actor, propertyId, id, property.Visibility(), room.Visibility(),
            publish, !publish || ready, out var updated);
        if (change != VisibilityChange.Applied)
            return VisibilityError(change);
        room.Status = updated.Status;
        room.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(Project(room));
    }

    public async Task<IResult> GetOwnedRoomAsync(PropertyActor actor, Guid propertyId, Guid id, CancellationToken token)
    {
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token);
        var room = property is null ? null : await LoadRoomAsync(propertyId, id, token);
        return room is null ? PropertyEndpoints.NotFound() : Results.Ok(Project(room));
    }

    public async Task<IResult> GetPublicRoomAsync(Guid propertyId, Guid id, CancellationToken token)
    {
        // One query keeps property visibility and room data consistent even if the owner is hiding the parent.
        var record = await (from room in db.Set<RoomRow>().AsNoTracking()
                            join property in db.Set<PropertyRow>().AsNoTracking() on room.RentalPropertyId equals property.Id
                            where room.Id == id && property.Id == propertyId && room.DeletedAt == null &&
                                property.DeletedAt == null && property.Status == PropertyStatus.Published &&
                                room.Status != RoomStatus.Hidden
                            select new { Room = room, Tiers = room.PriceTiers, property.OwnerUserId, property.Status })
            .SingleOrDefaultAsync(token);
        if (record is null || !PropertyVisibility.GetRoomAccess(default, propertyId, id,
            new(propertyId, record.OwnerUserId, record.Status), record.Room.Visibility()).CanView)
            return PropertyEndpoints.NotFound();

        return Results.Ok(Project(record.Room, record.Tiers));
    }

    private Task<RoomRow?> LoadRoomAsync(Guid propertyId, Guid id, CancellationToken token) =>
        db.Set<RoomRow>().Include(row => row.PriceTiers).SingleOrDefaultAsync(row =>
            row.Id == id && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);

    private static IResult RoomNumberConflict() =>
        PropertyEndpoints.Conflict("room_duplicate_number", "Số phòng đã được sử dụng trong tài sản này.");

    private static IResult VisibilityError(VisibilityChange change) => change switch
    {
        VisibilityChange.ResourceUnavailable => PropertyEndpoints.NotFound(),
        VisibilityChange.PreconditionsNotMet => PropertyEndpoints.Conflict("listing_not_ready", "Vui lòng cấu hình giá trước khi công khai."),
        _ => PropertyEndpoints.Conflict("listing_state_conflict", "Trạng thái hiện tại không cho phép thay đổi hiển thị.")
    };

    private static object Project(RoomRow row, IEnumerable<RoomPriceTierRow>? tiers = null) => new
    {
        row.Id,
        row.RentalPropertyId,
        row.RoomNumber,
        row.Floor,
        row.AreaM2,
        row.MaxOccupants,
        Status = row.Status.ToString(),
        PricingMode = row.PricingMode.ToString(),
        row.MonthlyRent,
        PriceTiers = (tiers ?? row.PriceTiers).OrderBy(tier => tier.OccupantCount)
            .Select(tier => new { tier.OccupantCount, tier.MonthlyRent })
    };
}
