using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

/// <summary>
/// The one rule for a held place, shared by the public search, the public detail pages and the rooms of the landlord.
/// It is worked out on every read and never stored, so commands keep deciding on the stored status of the room.
/// Its result may reach a guest only as a status, never the period, the applicant or the number of requests.
/// </summary>
internal static class ListingHolds
{
    // Nullable IDs as in the request: exactly one of them is set.
    public sealed record Hold(Guid? RoomId, Guid? RentalPropertyId, bool Occupied);

    /// <summary>
    /// Places that cannot be rented now. A fully signed contract occupies its place from its first day until the
    /// handover is confirmed, however late that is. Any other accepted request, or a signed contract that has not
    /// started, reserves the place when less than the shortest rental of the property is free before it starts.
    /// </summary>
    public static IQueryable<Hold> Current(TroneeDbContext db, DateTimeOffset now)
    {
        var today = VietnamCalendar.Today(now);
        // SQL, because the provider cannot add a number of months from a column to a date parameter.
        return db.Database.SqlQuery<Hold>($"""
            SELECT request."RoomId", request."RentalPropertyId",
                contract."RentalRequestId" IS NOT NULL AND contract."StartDate" <= {today} AS "Occupied"
            FROM "RentalRequests" request
            LEFT JOIN "Rooms" room ON room."Id" = request."RoomId"
            JOIN "RentalPropertyPolicies" policy
                ON policy."RentalPropertyId" = COALESCE(request."RentalPropertyId", room."RentalPropertyId")
            LEFT JOIN "RentalContracts" contract ON contract."RentalRequestId" = request."Id"
                AND contract."Status" NOT IN ('Preparing', 'PendingSignatures', 'SigningExpired')
            WHERE request."Status" = 'Accepted'
                AND contract."ReturnedAt" IS NULL
                AND COALESCE(contract."Status" NOT IN ('AwaitingSettlement', 'Completed'), request."ExpectedEndDate" > {today})
                AND COALESCE(contract."StartDate", request."DesiredStartDate")
                    < {today}::date + make_interval(months => policy."MinRentalMonths")
            """);
    }

    /// <summary>Returns Occupied or Reserved for each of the given rooms and whole properties that is held.</summary>
    public static async Task<Dictionary<Guid, RoomStatus>> FindAsync(TroneeDbContext db, DateTimeOffset now,
        IReadOnlyCollection<Guid> roomIds, IReadOnlyCollection<Guid> wholePropertyIds, CancellationToken token) =>
        (await Current(db, now)
            .Where(hold => roomIds.Contains(hold.RoomId!.Value) || wholePropertyIds.Contains(hold.RentalPropertyId!.Value))
            .ToListAsync(token))
        .GroupBy(hold => (hold.RoomId ?? hold.RentalPropertyId)!.Value)
        .ToDictionary(place => place.Key, place => place.Any(hold => hold.Occupied) ? RoomStatus.Occupied : RoomStatus.Reserved);

    public static async Task<RoomStatus> RoomStatusAsync(TroneeDbContext db, DateTimeOffset now, RoomRow room, CancellationToken token) =>
        Status(room.Status, await FindAsync(db, now, [room.Id], [], token), room.Id);

    /// <summary>A hold only changes a place that is otherwise available. Occupied and Maintenance stay as they are.</summary>
    public static RoomStatus Status(RoomStatus operational, Dictionary<Guid, RoomStatus> held, Guid placeId) =>
        operational == RoomStatus.Available ? held.GetValueOrDefault(placeId, operational) : operational;
}
