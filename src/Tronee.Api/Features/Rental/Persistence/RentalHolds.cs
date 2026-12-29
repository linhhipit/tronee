using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental.Persistence;

/// <summary>A period in which a place is promised to somebody. Exactly one of the two IDs is set.</summary>
internal sealed class RentalHold
{
    public Guid? RoomId { get; init; }
    public Guid? RentalPropertyId { get; init; }
    public DateOnly Start { get; init; }
    public DateOnly End { get; init; }

    /// <summary>A signed contract keeps its place after End until the handover is confirmed.</summary>
    public bool IsSigned { get; init; }
}

/// <summary>The one rule for places that another rental holds, shared by the commands and the work items.</summary>
internal static class RentalHolds
{
    /// <summary>
    /// The periods of accepted requests. A fully signed contract replaces the period of its request, and frees the
    /// place once it is handed over.
    /// </summary>
    public static IQueryable<RentalHold> Committed(TroneeDbContext db) =>
        from request in db.Set<RentalRequestRow>().AsNoTracking()
        where request.Status == RentalRequestStatus.Accepted
        from contract in db.Set<RentalContractRow>().Where(contract => contract.RentalRequestId == request.Id &&
            contract.Status != RentalContractStatus.Preparing &&
            contract.Status != RentalContractStatus.PendingSignatures &&
            contract.Status != RentalContractStatus.SigningExpired).DefaultIfEmpty()
        where contract == null || contract.ReturnedAt == null &&
            contract.Status != RentalContractStatus.AwaitingSettlement &&
            contract.Status != RentalContractStatus.Completed
        select new RentalHold
        {
            RoomId = request.RoomId,
            RentalPropertyId = request.RentalPropertyId,
            Start = contract == null ? request.DesiredStartDate : contract.StartDate,
            End = contract == null ? request.ExpectedEndDate : contract.EndDate,
            IsSigned = contract != null
        };

    public static IQueryable<RentalHold> ForTarget(TroneeDbContext db, RentalTarget target)
    {
        var (roomId, propertyId) = (target.RoomId, target.RentalPropertyId);
        return Committed(db).Where(hold => hold.RoomId == roomId && hold.RentalPropertyId == propertyId);
    }

    public static async Task<bool> HasHandoverConflictAsync(TroneeDbContext db, RentalTarget target,
        RentalPeriod period, DateTimeOffset decisionAt, CancellationToken token)
    {
        var today = VietnamCalendar.Today(decisionAt);
        return period.Start <= today && await NotReturned(ForTarget(db, target), today).AnyAsync(token);
    }

    /// <summary>
    /// Places that an earlier tenant should have returned by today. They block whoever starts today or earlier. A request
    /// with an unpaid deposit has no signed contract, so its own hold is never one of them.
    /// </summary>
    public static IQueryable<RentalHold> NotReturned(IQueryable<RentalHold> holds, DateOnly today) =>
        holds.Where(hold => hold.IsSigned && hold.End <= today);
}
