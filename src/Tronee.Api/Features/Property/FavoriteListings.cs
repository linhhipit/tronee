using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal enum FavoriteType { Property, Room }

internal sealed record FavoriteRequest(string? Type, Guid? Id);
internal sealed record FavoriteStatusRequest(Guid[]? PropertyIds, Guid[]? RoomIds);
internal sealed record FavoriteStatusView(IReadOnlyList<Guid> PropertyIds, IReadOnlyList<Guid> RoomIds);

/// <summary>A saved place. Both cards are null when the place is not public, and nothing says why.</summary>
internal sealed record FavoriteView(string Type, Guid Id, DateTimeOffset SavedAt, bool Available,
    PublicListingItem? Listing, PublicRoomingHouse? RoomingHouse);
internal sealed record FavoritePage(IReadOnlyList<FavoriteView> Items, string? NextCursor);

/// <summary>The saved places of one account. Every query starts from the ID of the caller.</summary>
internal sealed class FavoriteListings(TroneeDbContext db, PublicListingLookup lookup, PublicListings listings, TimeProvider clock)
{
    public const int MaximumStatusIds = 100;

    public async Task<IResult> SaveAsync(Guid userId, FavoriteRequest input, CancellationToken token)
    {
        if (!TryRead(input, out var type, out var id))
            return InvalidPlace();
        // Repeating a save succeeds also when the place was hidden in the meantime.
        if (await Saved(userId, type, id).AnyAsync(token))
            return Results.NoContent();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Hiding a property or one of its rooms locks this row, so a save either comes before it or sees its result.
        await db.Database.ExecuteSqlAsync(type == FavoriteType.Property
            ? (FormattableString)$"""SELECT 1 FROM "RentalProperties" WHERE "Id" = {id} FOR SHARE"""
            : $"""
              SELECT 1 FROM "RentalProperties"
              WHERE "Id" = (SELECT "RentalPropertyId" FROM "Rooms" WHERE "Id" = {id}) FOR SHARE
              """, token);
        Guid? propertyId = type == FavoriteType.Property ? id : null;
        Guid? roomId = type == FavoriteType.Room ? id : null;
        var found = await lookup.FindAsync(propertyId is null ? [] : [id], roomId is null ? [] : [id], token);
        if (!found.ContainsKey(id))
            return IdentityEndpoints.Problem(404, "favorite_listing_unavailable", "Chỗ này không còn công khai nên chưa thể lưu.");

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "FavoriteListings" ("Id", "UserId", "RentalPropertyId", "RoomId", "CreatedAt")
            VALUES ({Guid.CreateVersion7()}, {userId}, {propertyId}, {roomId}, {clock.GetUtcNow()})
            ON CONFLICT DO NOTHING
            """, token);
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    public async Task<IResult> RemoveAsync(Guid userId, FavoriteRequest input, CancellationToken token)
    {
        if (!TryRead(input, out var type, out var id))
            return InvalidPlace();

        await Saved(userId, type, id).ExecuteDeleteAsync(token);
        return Results.NoContent();
    }

    public async Task<IResult> ListAsync(Guid userId, int? limit, string? cursor, CancellationToken token)
    {
        var size = limit ?? PublicListingFilter.DefaultLimit;
        if (size is < 1 or > PublicListingFilter.MaximumLimit || !NotificationEndpoints.TryReadCursor(cursor, out var after))
            return PropertyEndpoints.Invalid("favorite_invalid_query", "Phân trang danh sách đã lưu không hợp lệ.");

        // One snapshot, so a place hidden during the read is either fully shown or not shown at all.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var saved = db.Set<FavoriteListingRow>().AsNoTracking().Where(row => row.UserId == userId);
        if (after is { } position)
        {
            saved = saved.Where(row => EF.Functions.LessThan(
                ValueTuple.Create(row.CreatedAt, row.Id), ValueTuple.Create(position.CreatedAt, position.Id)));
        }

        var rows = await saved.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Take(size + 1).ToListAsync(token);
        var page = rows.Take(size).ToArray();
        var cards = await listings.FindAsync([.. page.Where(row => row.RentalPropertyId != null).Select(row => row.RentalPropertyId!.Value)],
            [.. page.Where(row => row.RoomId != null).Select(row => row.RoomId!.Value)], token);
        var items = page.Select(row =>
        {
            var id = (row.RoomId ?? row.RentalPropertyId)!.Value;
            var listing = cards.Listings.GetValueOrDefault(id);
            var house = cards.RoomingHouses.GetValueOrDefault(id);
            return new FavoriteView((row.RoomId is null ? FavoriteType.Property : FavoriteType.Room).ToString(), id, row.CreatedAt,
                listing is not null || house is not null, listing, house);
        }).ToArray();
        return Results.Ok(new FavoritePage(items, rows.Count > size
            ? NotificationEndpoints.WriteCursor(new(page[^1].CreatedAt, page[^1].Id)) : null));
    }

    public async Task<IResult> StatusAsync(Guid userId, FavoriteStatusRequest input, CancellationToken token)
    {
        var (properties, rooms) = (input.PropertyIds ?? [], input.RoomIds ?? []);
        if (properties.Length + rooms.Length > MaximumStatusIds)
            return PropertyEndpoints.Invalid("favorite_too_many", $"Chỉ kiểm tra được tối đa {MaximumStatusIds} chỗ mỗi lần.");

        var saved = await db.Set<FavoriteListingRow>().AsNoTracking()
            .Where(row => row.UserId == userId &&
                (properties.Contains(row.RentalPropertyId!.Value) || rooms.Contains(row.RoomId!.Value)))
            .Select(row => new { row.RentalPropertyId, row.RoomId }).ToListAsync(token);
        return Results.Ok(new FavoriteStatusView(
            [.. saved.Where(row => row.RentalPropertyId != null).Select(row => row.RentalPropertyId!.Value)],
            [.. saved.Where(row => row.RoomId != null).Select(row => row.RoomId!.Value)]));
    }

    private IQueryable<FavoriteListingRow> Saved(Guid userId, FavoriteType type, Guid id)
    {
        var mine = db.Set<FavoriteListingRow>().Where(row => row.UserId == userId);
        return type == FavoriteType.Property ? mine.Where(row => row.RentalPropertyId == id) : mine.Where(row => row.RoomId == id);
    }

    internal static bool TryRead(FavoriteRequest input, out FavoriteType type, out Guid id)
    {
        id = input.Id ?? Guid.Empty;
        type = input.Type == nameof(FavoriteType.Room) ? FavoriteType.Room : FavoriteType.Property;
        return id != Guid.Empty && input.Type is (nameof(FavoriteType.Property) or nameof(FavoriteType.Room));
    }

    private static IResult InvalidPlace() =>
        PropertyEndpoints.Invalid("favorite_invalid", "Vui lòng chọn đúng khu trọ, nhà hoặc phòng.");
}
