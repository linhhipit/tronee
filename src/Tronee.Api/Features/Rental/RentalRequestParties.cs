using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental;

/// <summary>Lets other features ask who is on the two sides of a rental request. The IDs must not reach a response.</summary>
internal sealed class RentalRequestParties(TroneeDbContext db)
{
    /// <summary>Returns the landlord to the applicant and the applicant to the landlord, also when the place is hidden or deleted.
    /// Null for an unknown request and for everybody else.</summary>
    public async Task<Guid?> FindOtherPartyAsync(Guid userId, Guid requestId, CancellationToken token)
    {
        var parties = await FindAsync(requestId, token);
        return parties is null ? null
            : parties.ApplicantUserId == userId ? parties.OwnerUserId
            : parties.OwnerUserId == userId ? parties.ApplicantUserId : null;
    }

    public async Task<bool> IsPartyAsync(Guid userId, Guid requestId, bool asLandlord, CancellationToken token) =>
        await FindAsync(requestId, token) is { } parties &&
        (asLandlord ? parties.OwnerUserId : parties.ApplicantUserId) == userId;

    private Task<Parties?> FindAsync(Guid requestId, CancellationToken token) => (
            from request in db.Set<RentalRequestRow>().AsNoTracking()
            from room in db.Set<RoomRow>().Where(room => room.Id == request.RoomId).DefaultIfEmpty()
            from property in db.Set<PropertyRow>().Where(property =>
                property.Id == request.RentalPropertyId || property.Id == room!.RentalPropertyId)
            where request.Id == requestId
            select new Parties(request.ApplicantUserId, property.OwnerUserId)).SingleOrDefaultAsync(token);

    private sealed record Parties(Guid ApplicantUserId, Guid OwnerUserId);
}
