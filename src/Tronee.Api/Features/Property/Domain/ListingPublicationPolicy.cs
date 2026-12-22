namespace Tronee.Api.Features.Property.Domain;

internal enum ListingMediaType
{
    Image = 1,
    Panorama360 = 2,
    Video = 3
}

internal enum ListingCoverDeleteOutcome
{
    DeleteKeepCover,
    DeleteAndPromoteReplacement,
    DeleteLastAllowed,
    BlockedWhilePublic
}

internal enum PropertyPublicationGate
{
    Allowed,
    NotApproved,
    AlreadyPublished,
    RentalPolicyRequired,
    CoverRequired,
    WholePropertyRentRequired
}

internal enum RoomPublicationGate
{
    Allowed,
    StateConflict,
    ParentPropertyNotPublished,
    RentalPolicyRequired,
    CoverRequired,
    ValidPriceRequired
}

internal enum RoomPricingUpdateOutcome
{
    Allowed,
    InvalidPrice,
    PublishedPriceRequired
}

internal static class ListingPublicationPolicy
{
    public static bool TryParseSupportedMediaType(string? value, out ListingMediaType mediaType)
    {
        if (value is null or "Image")
        {
            mediaType = ListingMediaType.Image;
            return true;
        }

        mediaType = default;
        return false;
    }

    public static ListingCoverDeleteOutcome EvaluateCoverDeletion(
        bool isCover,
        bool isPubliclyVisible,
        IReadOnlyList<Guid> remainingImageIds,
        out Guid? replacementCoverId)
    {
        replacementCoverId = null;
        if (!isCover)
            return ListingCoverDeleteOutcome.DeleteKeepCover;

        if (remainingImageIds.Count > 0)
        {
            replacementCoverId = remainingImageIds.OrderBy(id => id).First();
            return ListingCoverDeleteOutcome.DeleteAndPromoteReplacement;
        }

        return isPubliclyVisible
            ? ListingCoverDeleteOutcome.BlockedWhilePublic
            : ListingCoverDeleteOutcome.DeleteLastAllowed;
    }

    public static PropertyPublicationGate CanPublishProperty(
        PropertyStatus status,
        bool hasRentalPolicy,
        bool hasCoverImage,
        bool isWholeProperty,
        decimal? monthlyRent)
    {
        if (status is PropertyStatus.Pending or PropertyStatus.Rejected)
            return PropertyPublicationGate.NotApproved;
        if (status == PropertyStatus.Published)
            return PropertyPublicationGate.AlreadyPublished;
        if (!hasRentalPolicy)
            return PropertyPublicationGate.RentalPolicyRequired;
        if (!hasCoverImage)
            return PropertyPublicationGate.CoverRequired;
        if (isWholeProperty && !PropertySubmission.IsRent(monthlyRent))
            return PropertyPublicationGate.WholePropertyRentRequired;

        return PropertyPublicationGate.Allowed;
    }

    public static RoomPublicationGate CanPublishRoom(
        PropertyStatus propertyStatus,
        RoomStatus roomStatus,
        bool hasRentalPolicy,
        bool hasRoomCoverImage,
        RoomDraftCreation.PricingMode pricingMode,
        int maxOccupants,
        decimal? monthlyRent,
        IReadOnlyList<(int OccupantCount, decimal MonthlyRent)> priceTiers)
    {
        if (roomStatus is not (RoomStatus.Available or RoomStatus.Reserved or RoomStatus.Occupied or RoomStatus.Maintenance))
            return RoomPublicationGate.StateConflict;
        if (propertyStatus != PropertyStatus.Published)
            return RoomPublicationGate.ParentPropertyNotPublished;
        if (!hasRentalPolicy)
            return RoomPublicationGate.RentalPolicyRequired;
        if (!hasRoomCoverImage)
            return RoomPublicationGate.CoverRequired;
        if (!HasValidPublishPrice(pricingMode, maxOccupants, monthlyRent, priceTiers))
            return RoomPublicationGate.ValidPriceRequired;

        return RoomPublicationGate.Allowed;
    }

    public static bool MeetsPublicPropertyRequirements(
        bool hasRentalPolicy,
        bool hasCoverImage,
        bool isWholeProperty,
        decimal? monthlyRent) =>
        CanPublishProperty(PropertyStatus.Hidden, hasRentalPolicy, hasCoverImage, isWholeProperty, monthlyRent) ==
        PropertyPublicationGate.Allowed;

    public static bool MeetsPublicRoomRequirements(
        RoomStatus roomStatus,
        bool hasRentalPolicy,
        bool hasRoomCoverImage,
        RoomDraftCreation.PricingMode pricingMode,
        int maxOccupants,
        decimal? monthlyRent,
        IReadOnlyList<(int OccupantCount, decimal MonthlyRent)> priceTiers) =>
        CanPublishRoom(PropertyStatus.Published, roomStatus, hasRentalPolicy, hasRoomCoverImage, pricingMode,
            maxOccupants, monthlyRent, priceTiers) == RoomPublicationGate.Allowed;

    public static bool HasValidPublishPrice(
        RoomDraftCreation.PricingMode pricingMode,
        int maxOccupants,
        decimal? monthlyRent,
        IReadOnlyList<(int OccupantCount, decimal MonthlyRent)> priceTiers) =>
        pricingMode switch
        {
            RoomDraftCreation.PricingMode.Fixed =>
                priceTiers.Count == 0 && PropertySubmission.IsRent(monthlyRent),
            RoomDraftCreation.PricingMode.ByOccupancy =>
                monthlyRent is null && maxOccupants > 0 && priceTiers.Count == maxOccupants &&
                priceTiers.All(tier => tier.OccupantCount >= 1 && tier.OccupantCount <= maxOccupants &&
                    PropertySubmission.IsRent(tier.MonthlyRent)) &&
                priceTiers.Select(tier => tier.OccupantCount).Distinct().Count() == maxOccupants,
            _ => false
        };

    public static RoomPricingUpdateOutcome EvaluateRoomPricingUpdate(
        RoomDraftCreation.PricingMode pricingMode,
        int maxOccupants,
        bool isPublished,
        decimal? monthlyRent,
        IReadOnlyList<(int OccupantCount, decimal MonthlyRent)> priceTiers)
    {
        var validDraftPrices = pricingMode switch
        {
            RoomDraftCreation.PricingMode.Fixed =>
                priceTiers.Count == 0 && (monthlyRent is null || PropertySubmission.IsRent(monthlyRent)),
            RoomDraftCreation.PricingMode.ByOccupancy =>
                monthlyRent is null && maxOccupants > 0 &&
                priceTiers.All(tier => tier.OccupantCount >= 1 && tier.OccupantCount <= maxOccupants &&
                    PropertySubmission.IsRent(tier.MonthlyRent)) &&
                priceTiers.Select(tier => tier.OccupantCount).Distinct().Count() == priceTiers.Count,
            _ => false
        };

        if (!validDraftPrices)
            return RoomPricingUpdateOutcome.InvalidPrice;

        if (isPublished && !HasValidPublishPrice(pricingMode, maxOccupants, monthlyRent, priceTiers))
            return RoomPricingUpdateOutcome.PublishedPriceRequired;

        return RoomPricingUpdateOutcome.Allowed;
    }
}
