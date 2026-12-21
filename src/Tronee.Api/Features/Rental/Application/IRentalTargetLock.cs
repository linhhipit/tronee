using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

// Bound to the caller's transaction. The lock covers the canonical target even when
// no rental row exists, and is held until commit or rollback. T05 and T06 use the
// same lock namespace and acquire it before any lock by RentalRequestId.
internal interface IRentalTargetLock
{
    Task AcquireTargetAsync(RentalTarget target, CancellationToken cancellationToken);
}
