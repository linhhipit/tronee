using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Rental;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Support;

/// <summary>Checks that the requester may see the record a case is about. Each owner's own rule decides; support only reads.</summary>
internal sealed class SupportContexts(TroneeDbContext db, ContractQueries contracts, RentalRequestParties rentals)
{
    public Task<bool> CanReferToAsync(Guid userId, NotificationWorkspace workspace, SupportContextType type, Guid? id,
        CancellationToken token) => (type, id) switch
        {
            // Identity belongs to the account, so both workspaces may ask, also before there is a session.
            (SupportContextType.Kyc, null) => Task.FromResult(true),
            (SupportContextType.Kyc, { } session) =>
                db.Set<KycSessionRow>().AnyAsync(row => row.Id == session && row.UserId == userId, token),
            (SupportContextType.Contract, { } contract) => contracts.CanSeeAsync(
                workspace == NotificationWorkspace.Landlord ? ContractSide.Landlord : ContractSide.Tenant, userId, contract, token),
            (SupportContextType.RentalRequest, { } request) =>
                rentals.IsPartyAsync(userId, request, asLandlord: workspace == NotificationWorkspace.Landlord, token),
            _ => Task.FromResult(false)
        };
}
