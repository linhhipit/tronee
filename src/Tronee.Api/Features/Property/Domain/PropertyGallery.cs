using System.Collections.Immutable;
using Tronee.Api.Features.Files.Domain;

namespace Tronee.Api.Features.Property.Domain;

// Projected from the current property, including its shared version.
internal sealed record PropertyGalleryState(
    Guid PropertyId,
    Guid OwnerId,
    long Version,
    bool IsDeleted,
    PropertyStatus Status,
    ImmutableArray<Guid> AssetIds,
    Guid? CoverAssetId);

internal enum GalleryReplacementOutcome
{
    Changed,
    NoChange,
    PropertyUnavailable,
    InvalidInput,
    StaleVersion,
    AssetUnavailable,
    VersionLimitReached
}

internal static class PropertyGallery
{
    private const long MaxPropertyVersion = 9_007_199_254_740_991;

    // The caller supplies current Files facts and commits any update against the same property version.
    public static (GalleryReplacementOutcome Outcome, PropertyGalleryState? Updated) Replace(
        PropertyGalleryState current,
        PropertyActor actor,
        Guid propertyId,
        long expectedVersion,
        IReadOnlyList<Guid>? requestedAssetIds,
        Guid? coverAssetId,
        Func<Guid, ListingImageReference?> findAsset)
    {
        if (actor.Role != PropertyActorRole.Landlord || actor.UserId == Guid.Empty || propertyId == Guid.Empty || current.OwnerId != actor.UserId ||
            current.PropertyId != propertyId || current.IsDeleted)
        {
            return (GalleryReplacementOutcome.PropertyUnavailable, null);
        }

        if (expectedVersion is < 1 or > MaxPropertyVersion)
            return (GalleryReplacementOutcome.InvalidInput, null);

        if (current.Version != expectedVersion)
            return (GalleryReplacementOutcome.StaleVersion, null);

        if (requestedAssetIds is null)
            return (GalleryReplacementOutcome.InvalidInput, null);

        var assetIds = requestedAssetIds.ToImmutableArray();
        var assetIdSet = assetIds.ToHashSet();
        if (assetIdSet.Contains(Guid.Empty) || assetIdSet.Count != assetIds.Length ||
            (coverAssetId is { } explicitCover && !assetIdSet.Contains(explicitCover)))
        {
            return (GalleryReplacementOutcome.InvalidInput, null);
        }

        foreach (var assetId in assetIds)
        {
            if (!ListingImageReference.CanAttach(current.OwnerId, current.PropertyId, assetId, findAsset(assetId)))
                return (GalleryReplacementOutcome.AssetUnavailable, null);
        }

        var canonicalAssetIds = assetIds.Sort();
        var selectedCover = coverAssetId;
        if (selectedCover is null && !canonicalAssetIds.IsEmpty)
        {
            selectedCover = current.CoverAssetId is { } existingCover && assetIdSet.Contains(existingCover)
                ? existingCover
                : canonicalAssetIds[0];
        }

        var currentAssetIds = current.AssetIds.IsDefault ? ImmutableArray<Guid>.Empty : current.AssetIds;
        if (current.CoverAssetId == selectedCover && currentAssetIds.Length == assetIds.Length &&
            assetIdSet.SetEquals(currentAssetIds))
        {
            return (GalleryReplacementOutcome.NoChange, null);
        }

        if (current.Version == MaxPropertyVersion)
            return (GalleryReplacementOutcome.VersionLimitReached, null);

        return (GalleryReplacementOutcome.Changed, current with
        {
            Version = current.Version + 1,
            AssetIds = canonicalAssetIds,
            CoverAssetId = selectedCover
        });
    }
}
