using Tronee.Api.Features.Files.Domain;

namespace Tronee.Api.Features.Property;

internal sealed record StagedListingMedia(
    Guid AssetId,
    Guid OwnerId,
    Guid PropertyId,
    Guid? RoomId,
    string ObjectKey,
    bool IsOrdinaryImage,
    GalleryAssetPurpose Purpose,
    GalleryAssetStatus Status);

// Only an authorized storage adapter can resolve a staged listing upload or produce a public media URL.
internal interface IListingMediaStorage
{
    Task<StagedListingMedia?> ResolveUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
        CancellationToken token);
    Task<string?> TryGetPublicUrlAsync(string objectKey, CancellationToken token);
    // Called after the gallery row is deleted, so the public copy does not outlive it.
    Task RemoveUnusedAsync(string objectKey, CancellationToken token) => Task.CompletedTask;
}

internal sealed class UnavailableListingMediaStorage : IListingMediaStorage
{
    public Task<StagedListingMedia?> ResolveUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
        CancellationToken token) => Task.FromResult<StagedListingMedia?>(null);

    public Task<string?> TryGetPublicUrlAsync(string objectKey, CancellationToken token) =>
        Task.FromResult<string?>(null);
}
