using System.Collections.Immutable;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyGalleryTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly PropertyActor Owner = new(OwnerId, PropertyActorRole.Landlord);
    private static readonly Guid PropertyId = Guid.NewGuid();
    private static readonly Guid CoverId = new("00000000-0000-4000-8000-000000000002");
    private static readonly Guid OtherImageId = new("00000000-0000-4000-8000-000000000001");
    private const long MaxVersion = 9_007_199_254_740_991;

    [Fact]
    public void ReplacementUsesPropertyVersionAfterAnEditOutsideTheGallery()
    {
        var beforeEdit = Current(5);
        var afterEdit = beforeEdit with { Version = 6, Status = PropertyStatus.Hidden };

        var stale = PropertyGallery.Replace(afterEdit, Owner, PropertyId, 5, [OtherImageId], OtherImageId,
            _ => throw new InvalidOperationException("A stale request must not read Files."));
        Assert.Equal(GalleryReplacementOutcome.StaleVersion, stale.Outcome);
        Assert.Null(stale.Updated);
        Assert.Equal(CoverId, afterEdit.CoverAssetId);
        Assert.Equal(6, afterEdit.Version);

        var fresh = Replace(afterEdit, [OtherImageId], OtherImageId);
        Assert.Equal(GalleryReplacementOutcome.Changed, fresh.Outcome);
        var updated = Assert.IsType<PropertyGalleryState>(fresh.Updated);
        Assert.Equal(7, updated.Version);
        Assert.Equal(OtherImageId, updated.CoverAssetId);
        Assert.Equal(PropertyStatus.Hidden, updated.Status);
    }

    [Fact]
    public void SecondReplacementUsingSameVersionIsStaleAndCanRetryWithCurrentVersion()
    {
        var current = Current(12);
        var first = Replace(current, [CoverId, OtherImageId], OtherImageId);
        Assert.Equal(GalleryReplacementOutcome.Changed, first.Outcome);
        var updated = Assert.IsType<PropertyGalleryState>(first.Updated);
        Assert.Equal(13, updated.Version);

        var second = Replace(updated, [CoverId], CoverId, expectedVersion: 12);
        Assert.Equal(GalleryReplacementOutcome.StaleVersion, second.Outcome);
        Assert.Null(second.Updated);
        Assert.Equal<Guid>([OtherImageId, CoverId], updated.AssetIds);
        Assert.Equal(OtherImageId, updated.CoverAssetId);

        var retried = Replace(updated, [CoverId], CoverId);
        Assert.Equal(GalleryReplacementOutcome.Changed, retried.Outcome);
        Assert.Equal(14, retried.Updated!.Version);
        Assert.Equal(CoverId, retried.Updated.CoverAssetId);
    }

    [Fact]
    public void OnlyDirectOwnerOfTargetPropertyCanReplaceGallery()
    {
        var current = Current(7);
        var wrongOwner = DeniedTarget(current, Guid.NewGuid(), PropertyId);
        var emptyActor = DeniedTarget(current, Guid.Empty, PropertyId);
        var wrongProperty = DeniedTarget(current, OwnerId, Guid.NewGuid());
        var deleted = DeniedTarget(current with { IsDeleted = true }, OwnerId, PropertyId);

        Assert.All(new[] { wrongOwner, emptyActor, wrongProperty, deleted }, denial =>
        {
            Assert.Equal(GalleryReplacementOutcome.PropertyUnavailable, denial.Outcome);
            Assert.Null(denial.Updated);
        });
        Assert.Equal(CoverId, current.CoverAssetId);
        Assert.Equal(7, current.Version);
    }

    [Fact]
    public void AReadyAssetScopedToAnotherPropertyCannotBeAttachedEvenByItsOwner()
    {
        var current = Current(7);
        var result = PropertyGallery.Replace(current, Owner, PropertyId, 7, [CoverId, OtherImageId], OtherImageId,
            id => id == OtherImageId ? ReadyImage(id) with { PropertyId = Guid.NewGuid() } : ReadyImage(id));

        Assert.Equal(GalleryReplacementOutcome.AssetUnavailable, result.Outcome);
        Assert.Null(result.Updated);
        Assert.Equal(CoverId, Assert.Single(current.AssetIds));
        Assert.Equal(CoverId, current.CoverAssetId);
        Assert.Equal(7, current.Version);
        Assert.Equal(PropertyStatus.Published, current.Status);
    }

    [Fact]
    public void EvenAnUnchangedRequestMustUseCurrentlyEligibleFiles()
    {
        var current = Current(7);
        var result = PropertyGallery.Replace(current, Owner, PropertyId, 7, [CoverId], CoverId, _ => null);

        Assert.Equal(GalleryReplacementOutcome.AssetUnavailable, result.Outcome);
        Assert.Null(result.Updated);
    }

    [Fact]
    public void FirstImageBecomesCoverWithoutPublishingProperty()
    {
        var current = Current(9) with { AssetIds = [], CoverAssetId = null, Status = PropertyStatus.Hidden };
        var result = Replace(current, [CoverId], null);

        Assert.Equal(GalleryReplacementOutcome.Changed, result.Outcome);
        var updated = Assert.IsType<PropertyGalleryState>(result.Updated);
        Assert.Equal(CoverId, Assert.Single(updated.AssetIds));
        Assert.Equal(CoverId, updated.CoverAssetId);
        Assert.Equal(10, updated.Version);
        Assert.Equal(PropertyStatus.Hidden, updated.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingImageSetSortsAnImmutableSnapshotById(bool replaceExistingImage)
    {
        Guid[] currentIds = replaceExistingImage ? [CoverId, Guid.NewGuid()] : [CoverId];
        var current = Current(7) with { AssetIds = currentIds.ToImmutableArray() };
        Guid[] submittedIds = [CoverId, OtherImageId];
        var result = Replace(current, submittedIds, CoverId);
        var permutation = Replace(current, [OtherImageId, CoverId], CoverId);
        submittedIds[0] = Guid.Empty;

        Assert.Equal(GalleryReplacementOutcome.Changed, result.Outcome);
        var updated = Assert.IsType<PropertyGalleryState>(result.Updated);
        Assert.Equal<Guid>([OtherImageId, CoverId], updated.AssetIds);
        Assert.Equal(GalleryReplacementOutcome.Changed, permutation.Outcome);
        var permutedUpdate = Assert.IsType<PropertyGalleryState>(permutation.Updated);
        Assert.Equal<Guid>(updated.AssetIds, permutedUpdate.AssetIds);
        Assert.Equal(CoverId, updated.CoverAssetId);
        Assert.Equal(CoverId, permutedUpdate.CoverAssetId);
        Assert.Equal(8, updated.Version);
        Assert.Equal(8, permutedUpdate.Version);
        Assert.Equal(PropertyStatus.Published, updated.Status);
        Assert.Equal<Guid>(currentIds, current.AssetIds);

        var retry = Replace(updated, [CoverId, OtherImageId], CoverId);
        Assert.Equal(GalleryReplacementOutcome.NoChange, retry.Outcome);
        Assert.Null(retry.Updated);
    }

    [Fact]
    public void ChangingOnlyCoverAdvancesPropertyVersionOnce()
    {
        var current = Current(7) with { AssetIds = [CoverId, OtherImageId], CoverAssetId = OtherImageId };

        var result = Replace(current, [CoverId, OtherImageId], CoverId);

        Assert.Equal(GalleryReplacementOutcome.Changed, result.Outcome);
        var updated = Assert.IsType<PropertyGalleryState>(result.Updated);
        Assert.Equal<Guid>([OtherImageId, CoverId], updated.AssetIds);
        Assert.Equal(CoverId, updated.CoverAssetId);
        Assert.Equal(8, updated.Version);
        Assert.Equal(PropertyStatus.Published, updated.Status);
    }

    [Theory]
    [InlineData(7L)]
    [InlineData(MaxVersion)]
    public void PermutingGalleryWithLegacyOrderDoesNotConsumePropertyVersion(long version)
    {
        var current = Current(version) with { AssetIds = [CoverId, OtherImageId] };

        var reordered = Replace(current, [OtherImageId, CoverId], CoverId);

        Assert.Equal(GalleryReplacementOutcome.NoChange, reordered.Outcome);
        Assert.Null(reordered.Updated);
        Assert.Equal(version, current.Version);
    }

    [Fact]
    public void PermutationsStillRequireCurrentVersionAndEligibleFiles()
    {
        var current = Current(7) with { AssetIds = [OtherImageId, CoverId] };
        Guid[] permutedIds = [CoverId, OtherImageId];

        var stale = PropertyGallery.Replace(current, Owner, PropertyId, 6, permutedIds, CoverId,
            _ => throw new InvalidOperationException("A stale request must not read Files."));
        var unavailable = PropertyGallery.Replace(current, Owner, PropertyId, 7, permutedIds, CoverId,
            id => id == OtherImageId ? ReadyImage(id) with { OwnerId = Guid.Empty } : ReadyImage(id));

        Assert.Equal(GalleryReplacementOutcome.StaleVersion, stale.Outcome);
        Assert.Null(stale.Updated);
        Assert.Equal(GalleryReplacementOutcome.AssetUnavailable, unavailable.Outcome);
        Assert.Null(unavailable.Updated);
    }

    [Fact]
    public void MalformedGalleryCannotReachFileLookupOrProduceAnUpdate()
    {
        var current = Current(7);
        AssertInvalid(null, CoverId);
        AssertInvalid([], CoverId);
        AssertInvalid([CoverId, CoverId], CoverId);
        AssertInvalid([CoverId, Guid.Empty], CoverId);
        AssertInvalid([CoverId], Guid.Empty);
        AssertInvalid([CoverId], OtherImageId);
        Assert.Equal(CoverId, current.CoverAssetId);

        void AssertInvalid(Guid[]? assets, Guid cover)
        {
            var result = PropertyGallery.Replace(current, Owner, PropertyId, 7, assets, cover,
                _ => throw new InvalidOperationException("An invalid gallery must not read Files."));
            Assert.Equal(GalleryReplacementOutcome.InvalidInput, result.Outcome);
            Assert.Null(result.Updated);
        }
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(-1L, false)]
    [InlineData(MaxVersion + 1, false)]
    [InlineData(long.MaxValue, false)]
    [InlineData(8L, true)]
    public void InvalidAndFutureExpectedVersionsCannotProduceAnUpdate(long expectedVersion, bool isStale)
    {
        var current = Current(7);
        var result = PropertyGallery.Replace(current, Owner, PropertyId, expectedVersion, [CoverId], CoverId,
            _ => throw new InvalidOperationException("Version checking must precede file lookup."));

        Assert.Equal(isStale ? GalleryReplacementOutcome.StaleVersion : GalleryReplacementOutcome.InvalidInput,
            result.Outcome);
        Assert.Null(result.Updated);
    }

    [Fact]
    public void UnchangedGalleryDoesNotConsumeVersionAndCannotBypassVersionCheck()
    {
        var current = Current(7);
        var noChange = Replace(current, [CoverId], CoverId);
        var stale = Replace(current, [CoverId], CoverId, expectedVersion: 6);

        Assert.Equal(GalleryReplacementOutcome.NoChange, noChange.Outcome);
        Assert.Null(noChange.Updated);
        Assert.Equal(GalleryReplacementOutcome.StaleVersion, stale.Outcome);
        Assert.Null(stale.Updated);
        Assert.Equal(7, current.Version);
    }

    [Fact]
    public void LastRepresentableVersionAllowsNoChangeButRejectsAnotherMutation()
    {
        var lastChange = Replace(Current(MaxVersion - 1), [OtherImageId], OtherImageId);
        Assert.Equal(GalleryReplacementOutcome.Changed, lastChange.Outcome);
        var current = Assert.IsType<PropertyGalleryState>(lastChange.Updated);
        Assert.Equal(MaxVersion, current.Version);

        var noChange = Replace(current, [OtherImageId], OtherImageId);
        var blocked = Replace(current, [CoverId], CoverId);
        Assert.Equal(GalleryReplacementOutcome.NoChange, noChange.Outcome);
        Assert.Null(noChange.Updated);
        Assert.Equal(GalleryReplacementOutcome.VersionLimitReached, blocked.Outcome);
        Assert.Null(blocked.Updated);
        Assert.Equal(OtherImageId, current.CoverAssetId);
        Assert.Equal(MaxVersion, current.Version);
    }

    [Theory]
    [InlineData((int)PropertyActorRole.Tenant)]
    [InlineData((int)PropertyActorRole.Admin)]
    public void RequiresLandlordPrivilegeEvenWhenActorOwnsProperty(int role)
    {
        var current = Current(7);
        var outcome = PropertyGallery.Replace(current, new(OwnerId, (PropertyActorRole)role), PropertyId, 7,
            [OtherImageId], OtherImageId, ReadyImage);

        Assert.Equal(GalleryReplacementOutcome.PropertyUnavailable, outcome.Outcome);
        Assert.Null(outcome.Updated);
    }

    [Fact]
    public void RemovingCoverChoosesReplacementAndClearingGalleryRemovesCover()
    {
        var current = Current(7) with { AssetIds = [CoverId, OtherImageId] };
        var removal = Replace(current, [OtherImageId], null);

        Assert.Equal(GalleryReplacementOutcome.Changed, removal.Outcome);
        var remaining = Assert.IsType<PropertyGalleryState>(removal.Updated);
        Assert.Equal(OtherImageId, remaining.CoverAssetId);
        Assert.Equal(8, remaining.Version);

        var cleared = Replace(remaining, [], null);
        Assert.Equal(GalleryReplacementOutcome.Changed, cleared.Outcome);
        var empty = Assert.IsType<PropertyGalleryState>(cleared.Updated);
        Assert.Empty(empty.AssetIds);
        Assert.Null(empty.CoverAssetId);
        Assert.Equal(PropertyStatus.Published, empty.Status);
        Assert.Equal(9, empty.Version);
        Assert.Equal(GalleryReplacementOutcome.NoChange, Replace(empty, [], null).Outcome);
    }

    [Fact]
    public void WithoutExplicitCoverKeepsExistingCoverOrUsesDeterministicSelection()
    {
        var current = Current(7);
        var added = Replace(current, [CoverId, OtherImageId], null);
        Assert.Equal(GalleryReplacementOutcome.Changed, added.Outcome);
        Assert.Equal(CoverId, added.Updated!.CoverAssetId);

        var empty = current with { AssetIds = [], CoverAssetId = null };
        var first = Replace(empty, [CoverId, OtherImageId], null);
        var permuted = Replace(empty, [OtherImageId, CoverId], null);
        Assert.Equal(GalleryReplacementOutcome.Changed, first.Outcome);
        Assert.Equal(GalleryReplacementOutcome.Changed, permuted.Outcome);
        Assert.Equal(OtherImageId, first.Updated!.CoverAssetId);
        Assert.Equal(OtherImageId, permuted.Updated!.CoverAssetId);
    }

    private static PropertyGalleryState Current(long version) =>
        new(PropertyId, OwnerId, version, IsDeleted: false, PropertyStatus.Published,
            ImmutableArray.Create(CoverId), CoverId);

    private static (GalleryReplacementOutcome Outcome, PropertyGalleryState? Updated) DeniedTarget(
        PropertyGalleryState current, Guid actorId, Guid propertyId) =>
        PropertyGallery.Replace(current, new(actorId, PropertyActorRole.Landlord), propertyId, current.Version, [OtherImageId], OtherImageId,
            _ => throw new InvalidOperationException("An unavailable property must not read Files."));

    private static (GalleryReplacementOutcome Outcome, PropertyGalleryState? Updated) Replace(
        PropertyGalleryState current, Guid[] requestedIds, Guid? coverId, long? expectedVersion = null) =>
        PropertyGallery.Replace(current, Owner, PropertyId, expectedVersion ?? current.Version, requestedIds, coverId,
            ReadyImage);

    private static ListingImageReference ReadyImage(Guid id) =>
        new(id, OwnerId, PropertyId, IsOrdinaryImage: true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
}
