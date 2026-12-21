using Tronee.Api.Features.Files.Domain;

namespace Tronee.UnitTests.Files;

public sealed class ListingImageReferenceTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid PropertyId = Guid.NewGuid();
    private static readonly Guid ImageId = Guid.NewGuid();
    private static readonly ListingImageReference ReadyImage =
        new(ImageId, OwnerId, PropertyId, IsOrdinaryImage: true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);

    [Fact]
    public void ReadyOrdinaryListingImageCanBeAttachedToItsOwnerAndProperty()
    {
        Assert.True(ListingImageReference.CanAttach(OwnerId, PropertyId, ImageId, ReadyImage));
    }

    [Fact]
    public void MissingMismatchedOrUnassignedReferenceIsDenied()
    {
        Assert.False(ListingImageReference.CanAttach(OwnerId, PropertyId, ImageId, null));
        Assert.False(ListingImageReference.CanAttach(OwnerId, PropertyId, Guid.NewGuid(), ReadyImage));
        Assert.False(ListingImageReference.CanAttach(Guid.NewGuid(), PropertyId, ImageId, ReadyImage));
        Assert.False(ListingImageReference.CanAttach(OwnerId, Guid.NewGuid(), ImageId, ReadyImage));
        Assert.False(ListingImageReference.CanAttach(Guid.Empty, PropertyId, ImageId,
            ReadyImage with { OwnerId = Guid.Empty }));
        Assert.False(ListingImageReference.CanAttach(OwnerId, Guid.Empty, ImageId,
            ReadyImage with { PropertyId = Guid.Empty }));
        Assert.False(ListingImageReference.CanAttach(OwnerId, PropertyId, Guid.Empty,
            ReadyImage with { Id = Guid.Empty }));
    }

    [Fact]
    public void NonImageAndOtherPurposesAreDeniedEvenWhenReady()
    {
        AssertDenied(ReadyImage with { IsOrdinaryImage = false });
        AssertDenied(ReadyImage with { Purpose = GalleryAssetPurpose.PropertyEvidence });
        AssertDenied(ReadyImage with { Purpose = default });
        AssertDenied(ReadyImage with { Purpose = (GalleryAssetPurpose)99 });
    }

    [Fact]
    public void OnlyReadyStatusIsEligible()
    {
        AssertDenied(ReadyImage with { Status = GalleryAssetStatus.Staged });
        AssertDenied(ReadyImage with { Status = GalleryAssetStatus.Quarantined });
        AssertDenied(ReadyImage with { Status = GalleryAssetStatus.Rejected });
        AssertDenied(ReadyImage with { Status = (GalleryAssetStatus)99 });
    }

    private static void AssertDenied(ListingImageReference asset) =>
        Assert.False(ListingImageReference.CanAttach(OwnerId, PropertyId, ImageId, asset));
}
