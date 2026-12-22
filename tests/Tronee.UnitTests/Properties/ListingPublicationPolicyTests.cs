using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class ListingPublicationPolicyTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("Image", true)]
    [InlineData("image", false)]
    [InlineData("Panorama360", false)]
    [InlineData("Video", false)]
    [InlineData("", false)]
    public void OnlyOrdinaryImageMediaTypeIsAcceptedByApi(string? input, bool expected)
    {
        var ok = ListingPublicationPolicy.TryParseSupportedMediaType(input, out var type);
        Assert.Equal(expected, ok);
        if (expected)
            Assert.Equal(ListingMediaType.Image, type);
    }

    [Fact]
    public void DeletingCoverPromotesSmallestRemainingImageOrBlocksLastPublicCover()
    {
        var first = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var second = Guid.Parse("00000000-0000-4000-8000-000000000002");

        Assert.Equal(ListingCoverDeleteOutcome.DeleteKeepCover,
            ListingPublicationPolicy.EvaluateCoverDeletion(isCover: false, isPubliclyVisible: true, [first], out var kept));
        Assert.Null(kept);

        Assert.Equal(ListingCoverDeleteOutcome.DeleteAndPromoteReplacement,
            ListingPublicationPolicy.EvaluateCoverDeletion(isCover: true, isPubliclyVisible: true, [second, first], out var promoted));
        Assert.Equal(first, promoted);

        Assert.Equal(ListingCoverDeleteOutcome.BlockedWhilePublic,
            ListingPublicationPolicy.EvaluateCoverDeletion(isCover: true, isPubliclyVisible: true, [], out var blocked));
        Assert.Null(blocked);

        Assert.Equal(ListingCoverDeleteOutcome.DeleteLastAllowed,
            ListingPublicationPolicy.EvaluateCoverDeletion(isCover: true, isPubliclyVisible: false, [], out var cleared));
        Assert.Null(cleared);
    }

    [Theory]
    [InlineData("Pending", true, true, false, null, "NotApproved")]
    [InlineData("Rejected", true, true, false, null, "NotApproved")]
    [InlineData("Published", true, true, false, null, "AlreadyPublished")]
    [InlineData("Hidden", false, true, false, null, "RentalPolicyRequired")]
    [InlineData("Hidden", true, false, false, null, "CoverRequired")]
    [InlineData("Hidden", true, true, true, null, "WholePropertyRentRequired")]
    [InlineData("Hidden", true, true, true, 0.0, "WholePropertyRentRequired")]
    [InlineData("Hidden", true, true, true, 12000000.0, "Allowed")]
    [InlineData("Hidden", true, true, false, null, "Allowed")]
    public void PropertyPublicationGateChecksAllQ04Requirements(
        string statusName, bool hasPolicy, bool hasCover, bool isWholeProperty, double? rent,
        string expectedName)
    {
        var status = Enum.Parse<PropertyStatus>(statusName);
        var expected = Enum.Parse<PropertyPublicationGate>(expectedName);
        var monthlyRent = rent is { } value ? (decimal?)Convert.ToDecimal(value) : null;
        Assert.Equal(expected, ListingPublicationPolicy.CanPublishProperty(status, hasPolicy, hasCover, isWholeProperty, monthlyRent));
    }

    [Fact]
    public void RoomPublicationGateChecksParentPolicyCoverAndPricing()
    {
        (int, decimal)[] completeTiers = [(1, 3_000_000m), (2, 3_500_000m)];
        (int, decimal)[] incompleteTiers = [(1, 3_000_000m)];

        Assert.Equal(RoomPublicationGate.StateConflict,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, (RoomStatus)99, true, true,
                RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        Assert.Equal(RoomPublicationGate.ParentPropertyNotPublished,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Hidden, RoomStatus.Available, true, true,
                RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        Assert.Equal(RoomPublicationGate.RentalPolicyRequired,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, RoomStatus.Available, false, true,
                RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        Assert.Equal(RoomPublicationGate.CoverRequired,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, RoomStatus.Available, true, false,
                RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        Assert.Equal(RoomPublicationGate.ValidPriceRequired,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, RoomStatus.Available, true, true,
                RoomDraftCreation.PricingMode.Fixed, 2, null, []));
        Assert.Equal(RoomPublicationGate.ValidPriceRequired,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, RoomStatus.Available, true, true,
                RoomDraftCreation.PricingMode.ByOccupancy, 2, null, incompleteTiers));
        foreach (var status in new[] { RoomStatus.Available, RoomStatus.Reserved, RoomStatus.Occupied, RoomStatus.Maintenance })
        {
            Assert.Equal(RoomPublicationGate.Allowed,
                ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, status, true, true,
                    RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        }
        Assert.Equal(RoomPublicationGate.Allowed,
            ListingPublicationPolicy.CanPublishRoom(PropertyStatus.Published, RoomStatus.Available, true, true,
                RoomDraftCreation.PricingMode.ByOccupancy, 2, null, completeTiers));
    }

    [Fact]
    public async Task DefaultMediaStorageAdapterReturnsUnavailable()
    {
        var storage = new UnavailableListingMediaStorage();
        Assert.Null(await storage.ResolveUploadAsync(Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), default));
        Assert.Null(await storage.TryGetPublicUrlAsync("fixtures/sample.jpg", default));
    }

    [Fact]
    public void PublicReadDefenseReusesExactQ04PropertyAndRoomGates()
    {
        (int, decimal)[] completeTiers = [(1, 3_000_000m), (2, 3_500_000m)];
        (int, decimal)[] incompleteTiers = [(1, 3_000_000m)];

        Assert.False(ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasRentalPolicy: false, hasCoverImage: true, isWholeProperty: false, monthlyRent: null));
        Assert.False(ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasRentalPolicy: true, hasCoverImage: false, isWholeProperty: false, monthlyRent: null));
        Assert.False(ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasRentalPolicy: true, hasCoverImage: true, isWholeProperty: true, monthlyRent: null));
        Assert.True(ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasRentalPolicy: true, hasCoverImage: true, isWholeProperty: true, monthlyRent: 10_000_000m));
        Assert.True(ListingPublicationPolicy.MeetsPublicPropertyRequirements(hasRentalPolicy: true, hasCoverImage: true, isWholeProperty: false, monthlyRent: null));

        Assert.False(ListingPublicationPolicy.MeetsPublicRoomRequirements(RoomStatus.Available, hasRentalPolicy: true, hasRoomCoverImage: false, RoomDraftCreation.PricingMode.Fixed, 2, 4_000_000m, []));
        Assert.False(ListingPublicationPolicy.MeetsPublicRoomRequirements(RoomStatus.Available, hasRentalPolicy: true, hasRoomCoverImage: true, RoomDraftCreation.PricingMode.ByOccupancy, 2, null, incompleteTiers));
        Assert.True(ListingPublicationPolicy.MeetsPublicRoomRequirements(RoomStatus.Occupied, hasRentalPolicy: true, hasRoomCoverImage: true, RoomDraftCreation.PricingMode.ByOccupancy, 2, null, completeTiers));
    }

    [Fact]
    public void RoomPricingUpdateValidatesDraftAndQ04RulesForHiddenAndPublishedRooms()
    {
        (int, decimal)[] completeTiers = [(1, 3_000_000m), (2, 3_600_000m)];
        (int, decimal)[] incompleteTiers = [(1, 3_000_000m)];
        (int, decimal)[] duplicateTiers = [(1, 3_000_000m), (1, 3_500_000m)];
        (int, decimal)[] outOfRangeTiers = [(1, 3_000_000m), (3, 4_000_000m)];

        Assert.Equal(RoomPricingUpdateOutcome.Allowed,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.Fixed, 2, isPublished: false, null, []));
        Assert.Equal(RoomPricingUpdateOutcome.Allowed,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.Fixed, 2, isPublished: true, 4_000_000m, []));
        Assert.Equal(RoomPricingUpdateOutcome.PublishedPriceRequired,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.Fixed, 2, isPublished: true, null, []));
        Assert.Equal(RoomPricingUpdateOutcome.InvalidPrice,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.Fixed, 2, isPublished: false, 0m, []));
        Assert.Equal(RoomPricingUpdateOutcome.InvalidPrice,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.Fixed, 2, isPublished: false, 3_500_000m, incompleteTiers));

        Assert.Equal(RoomPricingUpdateOutcome.Allowed,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: false, null, incompleteTiers));
        Assert.Equal(RoomPricingUpdateOutcome.Allowed,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: true, null, completeTiers));
        Assert.Equal(RoomPricingUpdateOutcome.PublishedPriceRequired,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: true, null, incompleteTiers));
        Assert.Equal(RoomPricingUpdateOutcome.InvalidPrice,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: false, 3_000_000m, completeTiers));
        Assert.Equal(RoomPricingUpdateOutcome.InvalidPrice,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: false, null, duplicateTiers));
        Assert.Equal(RoomPricingUpdateOutcome.InvalidPrice,
            ListingPublicationPolicy.EvaluateRoomPricingUpdate(RoomDraftCreation.PricingMode.ByOccupancy, 2, isPublished: false, null, outOfRangeTiers));
    }
}
