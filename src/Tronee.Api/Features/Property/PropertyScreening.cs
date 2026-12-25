using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Property;

/// <summary>The one screening result that the owner, the reviewer and the work items use.</summary>
internal static class PropertyScreening
{
    /// <summary>Returns the result of each evidence by its ID. The documents must be loaded.</summary>
    public static async Task<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>> CheckAsync(IPropertyVerification verification,
        IReadOnlyCollection<PropertyEvidenceRow> evidence, CancellationToken token)
    {
        var checks = await verification.GetScreeningsAsync([.. evidence.Select(row => new PropertyEvidenceFiles(row.RentalPropertyId,
            row.Id, [.. row.Documents.Select(document => new PrivatePropertyObject(document.ObjectKey, document.UploadedAt))]))], token);
        return evidence.ToDictionary(row => row.Id, row =>
            checks[row.Id] == PropertyEvidenceCheck.Checked &&
            row.Documents.Any(document => document.DocumentType == "OtherOwnershipEvidence")
                ? PropertyEvidenceCheck.RequiresManualReview : checks[row.Id]);
    }

    public static async Task<PropertyEvidenceCheck> CheckAsync(IPropertyVerification verification, PropertyEvidenceRow evidence,
        CancellationToken token) => (await CheckAsync(verification, [evidence], token))[evidence.Id];
}
