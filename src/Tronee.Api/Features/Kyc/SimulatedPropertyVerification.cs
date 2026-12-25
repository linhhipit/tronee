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

    public async Task<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>> GetScreeningsAsync(
        IReadOnlyCollection<PropertyEvidenceFiles> evidence, CancellationToken token)
    {
        var ids = evidence.Where(files => files.Documents is { Count: > 0 }).Select(files => files.PropertyId).Distinct().ToArray();
        var descriptions = !options.IsSimulated || ids.Length == 0 ? [] : await db.Set<PropertyRow>().AsNoTracking()
            .Where(row => ids.Contains(row.Id) && row.DeletedAt == null)
            .Select(row => new { row.Id, row.Description })
            .ToDictionaryAsync(row => row.Id, row => row.Description, token);

        return evidence.ToDictionary(files => files.EvidenceId, files =>
            KycDomain.EvaluateScreening(descriptions.GetValueOrDefault(files.PropertyId), files.Documents, options));
    }
}
