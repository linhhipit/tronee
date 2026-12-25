using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

/// <summary>The whole new set of amenities. An empty list removes all of them.</summary>
internal sealed record SaveAmenitiesRequest(IReadOnlyList<int>? AmenityIds);

internal sealed record AttachedAmenity(int Id, string Name, bool IsActive);

internal sealed record PublicAmenity(int Id, string Name);

internal sealed class PropertyAmenities(TroneeDbContext db, PropertyApplications applications, TimeProvider clock)
{
    private const int MaximumCount = 100;

    public async Task<IResult> GetPropertyAsync(PropertyActor actor, Guid propertyId, CancellationToken token) =>
        await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token) is null
            ? PropertyEndpoints.NotFound()
            : await DescribePropertyAsync(propertyId, token);

    public async Task<IResult> GetRoomAsync(PropertyActor actor, Guid propertyId, Guid roomId, CancellationToken token) =>
        await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token) is null ||
        await FindRoomAsync(propertyId, roomId, token) is null
            ? PropertyEndpoints.NotFound()
            : await DescribeRoomAsync(propertyId, roomId, token);

    public async Task<IResult> SavePropertyAsync(PropertyActor actor, Guid propertyId, SaveAmenitiesRequest input,
        CancellationToken token)
    {
        if (!IsValid(input))
            return InvalidAmenities();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // The property row also serializes two saves of the same set.
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();
        if (property.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
            return NotApproved();

        var links = await db.Set<PropertyAmenityRow>().Where(row => row.RentalPropertyId == propertyId).ToListAsync(token);
        var added = input.AmenityIds!.Except(links.Select(row => row.AmenityId)).ToArray();
        if (!await LockAttachableAsync(added, AmenityScope.Property, token))
            return InvalidAmenities();

        db.RemoveRange(links.Where(row => !input.AmenityIds!.Contains(row.AmenityId)));
        db.AddRange(added.Select(id => new PropertyAmenityRow { RentalPropertyId = propertyId, AmenityId = id }));
        property.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(token);
        var saved = await DescribePropertyAsync(propertyId, token);
        await transaction.CommitAsync(token);
        return saved;
    }

    /// <summary>Changes only what belongs to the room. The amenities of its property stay as they are.</summary>
    public async Task<IResult> SaveRoomAsync(PropertyActor actor, Guid propertyId, Guid roomId, SaveAmenitiesRequest input,
        CancellationToken token)
    {
        if (!IsValid(input))
            return InvalidAmenities();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null || property.Type.RentalMode != "ByRoom")
            return PropertyEndpoints.NotFound();
        if (property.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
            return NotApproved();
        var room = await FindRoomAsync(propertyId, roomId, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var links = await db.Set<RoomAmenityRow>().Where(row => row.RoomId == roomId).ToListAsync(token);
        var added = input.AmenityIds!.Except(links.Select(row => row.AmenityId)).ToArray();
        if (!await LockAttachableAsync(added, AmenityScope.Room, token))
            return InvalidAmenities();

        db.RemoveRange(links.Where(row => !input.AmenityIds!.Contains(row.AmenityId)));
        db.AddRange(added.Select(id => new RoomAmenityRow { RoomId = roomId, AmenityId = id }));
        room.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(token);
        var saved = await DescribeRoomAsync(propertyId, roomId, token);
        await transaction.CommitAsync(token);
        return saved;
    }

    /// <summary>For the public pages. An amenity that was turned off stays visible where it is attached.</summary>
    public static Task<PublicAmenity[]> ReadPublicPropertyAsync(TroneeDbContext db, Guid propertyId, CancellationToken token) =>
        OfProperty(db, propertyId).Select(row => new PublicAmenity(row.Id, row.Name)).ToArrayAsync(token);

    /// <summary>For the public pages: an amenity in both sources is shown once, as a shared one.</summary>
    public static async Task<(PublicAmenity[] Shared, PublicAmenity[] Private)> ReadPublicRoomAsync(TroneeDbContext db,
        Guid propertyId, Guid roomId, CancellationToken token)
    {
        var shared = await ReadPublicPropertyAsync(db, propertyId, token);
        var own = await OfRoom(db, roomId).Select(row => new PublicAmenity(row.Id, row.Name)).ToArrayAsync(token);
        return (shared, own.ExceptBy(shared.Select(row => row.Id), row => row.Id).ToArray());
    }

    // FOR SHARE conflicts with the lock of AmenityCatalog.UpdateAsync, so neither the state nor the scope
    // can change between this check and the commit. The foreign key alone does not block those changes.
    private async Task<bool> LockAttachableAsync(int[] ids, AmenityScope level, CancellationToken token)
    {
        if (ids.Length == 0)
            return true;
        var rows = await db.Set<AmenityRow>().FromSql($"""
            SELECT * FROM "Amenities" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR SHARE
            """).AsNoTracking().ToListAsync(token);
        return rows.Count == ids.Length && rows.All(row => row.IsActive && row.Scope.Allows(level));
    }

    private Task<RoomRow?> FindRoomAsync(Guid propertyId, Guid roomId, CancellationToken token) =>
        db.Set<RoomRow>().SingleOrDefaultAsync(row =>
            row.Id == roomId && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);

    private async Task<IResult> DescribePropertyAsync(Guid propertyId, CancellationToken token) =>
        Results.Ok(new { Amenities = await ReadAsync(OfProperty(db, propertyId), token) });

    private async Task<IResult> DescribeRoomAsync(Guid propertyId, Guid roomId, CancellationToken token) => Results.Ok(new
    {
        SharedAmenities = await ReadAsync(OfProperty(db, propertyId), token),
        PrivateAmenities = await ReadAsync(OfRoom(db, roomId), token)
    });

    private static Task<AttachedAmenity[]> ReadAsync(IQueryable<AmenityRow> amenities, CancellationToken token) =>
        amenities.Select(row => new AttachedAmenity(row.Id, row.Name, row.IsActive)).ToArrayAsync(token);

    private static IQueryable<AmenityRow> OfProperty(TroneeDbContext db, Guid propertyId) =>
        from link in db.Set<PropertyAmenityRow>().AsNoTracking()
        join amenity in db.Set<AmenityRow>() on link.AmenityId equals amenity.Id
        where link.RentalPropertyId == propertyId
        orderby amenity.Name, amenity.Id
        select amenity;

    private static IQueryable<AmenityRow> OfRoom(TroneeDbContext db, Guid roomId) =>
        from link in db.Set<RoomAmenityRow>().AsNoTracking()
        join amenity in db.Set<AmenityRow>() on link.AmenityId equals amenity.Id
        where link.RoomId == roomId
        orderby amenity.Name, amenity.Id
        select amenity;

    private static bool IsValid(SaveAmenitiesRequest input) =>
        input.AmenityIds is { Count: <= MaximumCount } ids && ids.Distinct().Count() == ids.Count;

    private static IResult InvalidAmenities() => PropertyEndpoints.Invalid("property_invalid_amenities",
        "Vui lòng chỉ chọn tiện ích đang dùng và phù hợp, mỗi tiện ích một lần.");

    private static IResult NotApproved() => PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt.");
}
