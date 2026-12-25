using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Features.WorkItems;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental;

/// <summary>Requests that wait for a decision and accepted requests that wait for the deposit.</summary>
internal sealed class RentalWorkItems(TroneeDbContext db) : IWorkItemSource
{
    public const string Decision = "rental-request-decision";
    public const string Sent = "rental-request-sent";
    public const string Deposit = "rental-deposit";
    private const string TargetType = "rental-request";
    private static readonly TimeSpan UrgentBeforeStart = TimeSpan.FromHours(72);

    public async Task<WorkItemBatch> ReadAsync(WorkItemQuery query, CancellationToken token)
    {
        var landlord = query.Workspace == WorkItemWorkspace.Landlord;
        var today = VietnamCalendar.Today(query.Now);
        var places = landlord ? Received(query.UserId, today) : SentBy(query.UserId);

        // A request whose start date has passed only waits for the expiry job and can no longer be decided.
        var pending = await places
            .Where(row => row.Request.Status == RentalRequestStatus.Pending && row.Request.DesiredStartDate >= today)
            .OrderBy(row => row.IsBlocked).ThenBy(row => row.Request.DesiredStartDate)
            .ThenBy(row => row.Request.CreatedAt).ThenBy(row => row.Request.Id)
            .Select(row => new
            {
                row.Request.Id,
                row.Request.DesiredStartDate,
                row.Request.CreatedAt,
                row.IsBlocked,
                row.PropertyId,
                row.PropertyName,
                row.RoomId,
                row.RoomNumber
            }).Take(WorkItemQuery.MaximumRows + 1).ToListAsync(token);
        var notReturned = RentalHolds.NotReturned(RentalHolds.Committed(db), today);
        var deposits = await (
            from row in places
            join deposit in db.Set<RentalDepositRow>() on row.Request.Id equals deposit.RentalRequestId
            where row.Request.Status == RentalRequestStatus.Accepted && deposit.Status == RentalDepositStatus.PendingPayment
            orderby deposit.PaymentDeadlineAt, deposit.RentalRequestId
            select new
            {
                row.Request.Id,
                deposit.PaymentDeadlineAt,
                deposit.CreatedAt,
                IsNotReturned = row.Request.DesiredStartDate <= today && notReturned.Any(hold =>
                    hold.RoomId != null && hold.RoomId == row.Request.RoomId ||
                    hold.RentalPropertyId != null && hold.RentalPropertyId == row.Request.RentalPropertyId),
                row.PropertyId,
                row.PropertyName,
                row.RoomId,
                row.RoomNumber
            }).Take(WorkItemQuery.MaximumRows + 1).ToListAsync(token);

        var items = pending.Take(WorkItemQuery.MaximumRows).Select(row => new WorkItem(landlord ? Decision : Sent,
                WorkItemPriority.P2,
                landlord && !row.IsBlocked ? WorkItemStatus.ActionRequired : WorkItemStatus.WaitingOther,
                VietnamCalendar.StartOf(row.DesiredStartDate.AddDays(1)), row.CreatedAt,
                new(row.PropertyId, row.PropertyName, row.RoomId, row.RoomNumber), new(TargetType, row.Id))
        {
            RaiseAt = VietnamCalendar.StartOf(row.DesiredStartDate) - UrgentBeforeStart
        })
            .Concat(deposits.Take(WorkItemQuery.MaximumRows).Select(row =>
            {
                // At the deadline Tronee settles the outcome. Nobody can pay or withdraw any more. Before it, the tenant
                // cannot pay while an earlier tenant still has the place.
                var closed = query.Now >= row.PaymentDeadlineAt;
                return new WorkItem(Deposit, WorkItemPriority.P1,
                    closed ? WorkItemStatus.Processing
                        : landlord || row.IsNotReturned ? WorkItemStatus.WaitingOther : WorkItemStatus.ActionRequired,
                    closed ? null : row.PaymentDeadlineAt, closed ? row.PaymentDeadlineAt : row.CreatedAt,
                    new(row.PropertyId, row.PropertyName, row.RoomId, row.RoomNumber), new(TargetType, row.Id));
            }));
        return new([.. items], pending.Count > WorkItemQuery.MaximumRows || deposits.Count > WorkItemQuery.MaximumRows);
    }

    // The applicant is not told that the place is promised to somebody else, so IsBlocked stays false.
    private IQueryable<Row> SentBy(Guid applicantId) =>
        from request in db.Set<RentalRequestRow>().AsNoTracking()
        where request.ApplicantUserId == applicantId
        from room in db.Set<RoomRow>().Where(room => room.Id == request.RoomId).DefaultIfEmpty()
        join property in db.Set<PropertyRow>() on request.RentalPropertyId ?? room!.RentalPropertyId equals property.Id
        select new Row
        {
            Request = request,
            PropertyId = property.Id,
            PropertyName = property.Name,
            RoomId = request.RoomId,
            RoomNumber = room!.RoomNumber,
            IsBlocked = false
        };

    // Two branches, so that each starts from the owner and uses the index of its target. Hidden and deleted places
    // stay included, because their landlord can still answer earlier requests. IsBlocked follows the check of an
    // acceptance: an overlapping period, or an earlier tenant who has not returned the place on the first day.
    private IQueryable<Row> Received(Guid ownerId, DateOnly today)
    {
        var holds = RentalHolds.Committed(db);
        var notReturned = RentalHolds.NotReturned(holds, today);
        var rooms =
            from property in db.Set<PropertyRow>().AsNoTracking()
            where property.OwnerUserId == ownerId
            join room in db.Set<RoomRow>() on property.Id equals room.RentalPropertyId
            join request in db.Set<RentalRequestRow>() on room.Id equals request.RoomId
            select new Row
            {
                Request = request,
                PropertyId = property.Id,
                PropertyName = property.Name,
                RoomId = request.RoomId,
                RoomNumber = room.RoomNumber,
                IsBlocked = holds.Any(hold => hold.RoomId == room.Id &&
                        hold.Start < request.ExpectedEndDate && request.DesiredStartDate < hold.End) ||
                    request.DesiredStartDate <= today && notReturned.Any(hold => hold.RoomId == room.Id)
            };
        var houses =
            from property in db.Set<PropertyRow>().AsNoTracking()
            where property.OwnerUserId == ownerId
            join request in db.Set<RentalRequestRow>() on property.Id equals request.RentalPropertyId
            select new Row
            {
                Request = request,
                PropertyId = property.Id,
                PropertyName = property.Name,
                RoomId = request.RoomId,
                RoomNumber = null,
                IsBlocked = holds.Any(hold => hold.RentalPropertyId == property.Id &&
                        hold.Start < request.ExpectedEndDate && request.DesiredStartDate < hold.End) ||
                    request.DesiredStartDate <= today && notReturned.Any(hold => hold.RentalPropertyId == property.Id)
            };
        return rooms.Concat(houses);
    }

    private sealed class Row
    {
        public required RentalRequestRow Request { get; init; }
        public Guid PropertyId { get; init; }
        public required string PropertyName { get; init; }
        public Guid? RoomId { get; init; }
        public string? RoomNumber { get; init; }
        public bool IsBlocked { get; init; }
    }
}
