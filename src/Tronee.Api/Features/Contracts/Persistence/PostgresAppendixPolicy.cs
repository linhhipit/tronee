using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

internal sealed class PostgresAppendixPolicy(TroneeDbContext db) : IContractAppendixPolicy
{
    // Only check the extension [current end, new end), outside the contract’s own hold.
    public async Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
        CancellationToken cancellationToken)
    {
        var (roomId, propertyId) = (target.RoomId, target.RentalPropertyId);
        return !await RentalHolds.Committed(db).AnyAsync(hold =>
            hold.RoomId == roomId && hold.RentalPropertyId == propertyId &&
            hold.Start < endExclusive && hold.End > start, cancellationToken);
    }

    // A transfer needs the held deposit, which does not exist yet, so none can be drafted.
    public bool IsEligibleIncomingTenant(Guid userId) => false;

    public TenantTransferFacts? GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
        IReadOnlyList<Guid> invoiceIds) => null;
}
