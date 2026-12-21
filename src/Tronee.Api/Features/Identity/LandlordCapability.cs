using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

// Call inside the transaction that approves the first application. The property feature owns that decision.
internal sealed class LandlordCapability(TroneeDbContext db)
{
    public async Task<bool> GrantAfterFirstApprovalAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Landlord approval requires the application's transaction.");
        }

        var promoted = await db.Set<AuthUser>().Where(user => user.Id == userId &&
                user.VerifiedAt != null && user.Role == AuthRoles.Tenant)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.Role, AuthRoles.Landlord), cancellationToken);

        return promoted == 1 || await db.Set<AuthUser>().AnyAsync(user =>
            user.Id == userId && user.VerifiedAt != null && user.Role == AuthRoles.Landlord, cancellationToken);
    }
}
