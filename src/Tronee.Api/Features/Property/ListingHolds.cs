using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

/// <summary>
/// The one rule for a held place, shared by the public search, the public detail pages and the rooms of the landlord.
/// It is worked out on every read and never stored, so commands keep deciding on the stored status of the room.
/// Its result may reach a guest only as a status, never the period, the applicant or the number of requests.
/// </summary>
internal static class ListingHolds
{
    /// <summary>
    /// Accepted requests that hold their place now: from today in Vietnam to the start of the period there is less
    /// than the shortest rental of the property. A period that already started leaves no free time either.
    /// </summary>
    public static IQueryable<RentalRequestRow> Current(TroneeDbContext db, DateTimeOffset now)
    {
        var today = VietnamCalendar.Today(now);
        // SQL, because the provider cannot add a number of months from a column to a date parameter.
        return db.Set<RentalRequestRow>().FromSql($"""
            SELECT request.* FROM "RentalRequests" request
            LEFT JOIN "Rooms" room ON room."Id" = request."RoomId"
            JOIN "RentalPropertyPolicies" policy
                ON policy."RentalPropertyId" = COALESCE(request."RentalPropertyId", room."RentalPropertyId")
            WHERE request."Status" = 'Accepted' AND request."ExpectedEndDate" > {today}
                AND request."DesiredStartDate" < {today}::date + make_interval(months => policy."MinRentalMonths")
            """).AsNoTracking();
    }

    /// <summary>Returns the IDs of the given rooms and whole properties that are held.</summary>
    public static async Task<HashSet<Guid>> FindAsync(TroneeDbContext db, DateTimeOffset now,
        IReadOnlyCollection<Guid> roomIds, IReadOnlyCollection<Guid> wholePropertyIds, CancellationToken token) =>
        await Current(db, now)
            .Where(request => roomIds.Contains(request.RoomId!.Value) || wholePropertyIds.Contains(request.RentalPropertyId!.Value))
            .Select(request => (request.RoomId ?? request.RentalPropertyId)!.Value).ToHashSetAsync(token);

    public static async Task<RoomStatus> RoomStatusAsync(TroneeDbContext db, DateTimeOffset now, RoomRow room, CancellationToken token) =>
        Status(room.Status, (await FindAsync(db, now, [room.Id], [], token)).Contains(room.Id));

    /// <summary>A hold only changes a place that is otherwise available. Occupied and Maintenance stay as they are.</summary>
    public static RoomStatus Status(RoomStatus operational, bool held) =>
        held && operational == RoomStatus.Available ? RoomStatus.Reserved : operational;
}
