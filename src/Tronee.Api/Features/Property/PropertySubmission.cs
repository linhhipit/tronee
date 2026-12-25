using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Property;

internal sealed record SubmitPropertyRequest(string? PropertyTypeCode, string? Name, string? Description,
    string? AddressLine, string? ProvinceCode, string? WardCode, decimal? Latitude, decimal? Longitude,
    string? ApplicantCapacity, IReadOnlyList<PropertyDocumentRequest>? Documents, decimal? MonthlyRent,
    long? ExpectedVersion = null);

internal sealed record PropertyDocumentRequest(Guid UploadId, string? DocumentType);
internal sealed record PrivatePropertyObject(string Key, DateTimeOffset UploadedAt);
internal sealed record PropertyEvidenceFiles(Guid PropertyId, Guid EvidenceId, IReadOnlyList<PrivatePropertyObject> Documents);

// Only an authorized storage adapter can resolve a staged immutable object, scoped by owner and property.
internal interface IPrivatePropertyStorage
{
    Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token);
}

internal interface IPropertyVerification
{
    Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token);

    /// <summary>Returns a result for each given evidence, by its ID, with a fixed number of queries.</summary>
    Task<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>> GetScreeningsAsync(
        IReadOnlyCollection<PropertyEvidenceFiles> evidence, CancellationToken token);

    /// <summary>The same rule for one evidence.</summary>
    async Task<PropertyEvidenceCheck> GetScreeningAsync(Guid propertyId, Guid evidenceId,
        IReadOnlyList<PrivatePropertyObject> documents, CancellationToken token) =>
        (await GetScreeningsAsync([new(propertyId, evidenceId, documents)], token))[evidenceId];
}

internal sealed class UnavailablePropertyVerification : IPropertyVerification, IPrivatePropertyStorage
{
    public Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token) => Task.FromResult(false);

    public Task<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>> GetScreeningsAsync(
        IReadOnlyCollection<PropertyEvidenceFiles> evidence, CancellationToken token) =>
        Task.FromResult<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>>(
            evidence.ToDictionary(files => files.EvidenceId, _ => PropertyEvidenceCheck.Unknown));

    public Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token) =>
        Task.FromResult<PrivatePropertyObject?>(null);
}

internal static class PropertySubmission
{
    public static bool HasRequiredDocuments(string? capacity, IEnumerable<string> types)
    {
        var documents = types.ToHashSet(StringComparer.Ordinal);
        return capacity switch
        {
            "Owner" => documents.Contains("OwnershipCertificate") || documents.Contains("OtherOwnershipEvidence"),
            "AuthorizedRepresentative" => documents.Contains("OwnershipCertificate") && documents.Contains("RentalAuthorization"),
            "Sublessor" => documents.Contains("OriginalLease") &&
                (documents.Contains("SubleaseClause") || documents.Contains("SubleaseAuthorization")),
            _ => false
        };
    }

    public static bool IsDocumentType(string? type) => type is "OwnershipCertificate" or "OtherOwnershipEvidence"
        or "RentalAuthorization" or "OriginalLease" or "SubleaseClause" or "SubleaseAuthorization";

    public static bool IsValidLocation(decimal? latitude, decimal? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 &&
        decimal.Round(latitude.Value, 7) == latitude && decimal.Round(longitude.Value, 7) == longitude;

    public static bool IsText(string? value, int max) =>
        value is not null && value.Trim() is { Length: > 0 } normalized &&
        normalized.EnumerateRunes().Count() <= max && !normalized.Contains('\0');

    public static bool IsRent(decimal? value) => value is > 0 and <= 999_999_999_999.99m &&
        decimal.Round(value.Value, 2) == value;
}
