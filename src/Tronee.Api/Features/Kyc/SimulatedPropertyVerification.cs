using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Kyc;

internal sealed class SimulatedPropertyVerification(
    TroneeDbContext db,
    SimulatedKycService kyc,
    KycOptions options) : IPropertyVerification, IPropertyVerificationMetadata
{
    public bool IsSimulated => options.IsSimulated;
    public string? ScreeningNotice => options.IsSimulated ? KycOptions.SimulatedScreeningNotice : null;
    public string? IdentityNotice => options.IsSimulated ? KycOptions.SimulatedIdentityNotice : null;

    public Task<string?> GetVerifiedNameAsync(Guid userId, DateTimeOffset now, CancellationToken token) =>
        kyc.GetCurrentLegalNameAsync(userId, now, token);

    public Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token) =>
        kyc.HasCurrentKycAsync(ownerId, now, token);

    public async Task<PropertyEvidenceCheck> GetScreeningAsync(
        Guid propertyId,
        Guid evidenceId,
        IReadOnlyList<PrivatePropertyObject> documents,
        CancellationToken token)
    {
        if (!options.IsSimulated || documents is not { Count: > 0 })
        {
            return PropertyEvidenceCheck.Unknown;
        }

        var description = await db.Set<PropertyRow>().AsNoTracking()
            .Where(row => row.Id == propertyId && row.DeletedAt == null)
            .Select(row => row.Description)
            .SingleOrDefaultAsync(token);

        return KycDomain.EvaluateScreening(description, documents, options);
    }
}
