namespace Tronee.Api.Features.Files.Domain;

internal enum GalleryAssetPurpose
{
    ListingImage = 1,
    PropertyEvidence,
    ChatAttachment
}

internal enum GalleryAssetStatus
{
    Staged,
    Quarantined,
    Ready,
    Rejected
}

// Metadata from Files after it has classified the media and resolved its property scope.
internal sealed record ListingImageReference(
    Guid Id,
    Guid OwnerId,
    Guid PropertyId,
    bool IsOrdinaryImage,
    GalleryAssetPurpose Purpose,
    GalleryAssetStatus Status)
{
    public static bool CanAttach(Guid ownerId, Guid propertyId, Guid assetId, ListingImageReference? asset) =>
        ownerId != Guid.Empty && propertyId != Guid.Empty && assetId != Guid.Empty &&
        asset is { IsOrdinaryImage: true, Purpose: GalleryAssetPurpose.ListingImage, Status: GalleryAssetStatus.Ready } &&
        asset.Id == assetId && asset.OwnerId == ownerId && asset.PropertyId == propertyId;
}
