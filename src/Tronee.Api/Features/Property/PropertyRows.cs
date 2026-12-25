using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Property;

internal sealed class PropertyRow
{
    public Guid Id { get; init; }
    public Guid OwnerUserId { get; init; }
    public string PropertyTypeCode { get; set; } = "";
    public PropertyTypeRow Type { get; set; } = null!;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? RulesText { get; set; }
    public string AddressLine { get; set; } = "";
    public string WardCode { get; set; } = "";
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public string? RejectedReason { get; set; }
    public Guid? ReviewedByAdminId { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public PropertyStatus Status { get; set; }
    public decimal? MonthlyRent { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    // The last change from hidden to public. Null when never public or published before this column existed.
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public PropertyApplicationRow Application { get; set; } = null!;

    public RoomingProperty Visibility() => new(Id, OwnerUserId, Status, DeletedAt != null);
    public PropertyReviewSnapshot ReviewSnapshot() => new(Id, OwnerUserId, Application.Version, Status,
        Application.Submission, new(AddressLine, WardCode, Latitude, Longitude), Application.EvidenceId,
        DeletedAt != null, ReviewedByAdminId is { } reviewer && ReviewedAt is { } reviewedAt
            ? new(reviewer, reviewedAt, RejectedReason ?? "", Application.EvidenceId) : null);
}

internal sealed class PropertyApplicationRow
{
    public Guid RentalPropertyId { get; init; }
    public Guid OwnerUserId { get; init; }
    public PropertyReviewSubmission Submission { get; init; }
    public long Version { get; set; } = 1;
    public Guid EvidenceId { get; set; }
}

internal sealed class PropertyEvidenceRow
{
    public Guid Id { get; init; }
    public Guid RentalPropertyId { get; init; }
    public string ApplicantCapacity { get; init; } = "";
    public List<PropertyDocumentRow> Documents { get; init; } = [];
}

internal sealed class PropertyDocumentRow
{
    public Guid Id { get; init; }
    public Guid EvidenceId { get; init; }
    public string DocumentType { get; init; } = "";
    public string ObjectKey { get; init; } = "";
    public DateTimeOffset UploadedAt { get; init; }
}

internal sealed class PropertyDecisionRow
{
    public Guid Id { get; init; }
    public Guid RentalPropertyId { get; init; }
    public Guid EvidenceId { get; init; }
    public Guid ReviewerId { get; init; }
    public DateTimeOffset ReviewedAt { get; init; }
    public string Reason { get; init; } = "";
    public string? ExceptionReason { get; init; }
    public bool Approved { get; init; }
    public PropertyEvidenceCheck EvidenceCheck { get; init; }
    public bool AuthorityConfirmed { get; init; }
    public bool NotificationStaged { get; set; }
}

internal sealed class PropertyTypeRow
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string RentalMode { get; init; } = "";
    public bool IsActive { get; init; }
}

internal sealed class ProvinceRow
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsActive { get; init; }
}

internal sealed class WardRow
{
    public string Code { get; init; } = "";
    public string ProvinceCode { get; init; } = "";
    public ProvinceRow Province { get; init; } = null!;
    public string Name { get; init; } = "";
    public bool IsActive { get; init; }
}

internal sealed class RoomRow
{
    public Guid Id { get; init; }
    public Guid RentalPropertyId { get; init; }
    public string RoomNumber { get; set; } = "";
    public int Floor { get; set; }
    public decimal AreaM2 { get; set; }
    public int MaxOccupants { get; set; }
    public RoomDraftCreation.PricingMode PricingMode { get; set; }
    public decimal? MonthlyRent { get; set; }
    public RoomStatus Status { get; set; } = RoomStatus.Available;
    public bool IsPublished { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    // The last change from hidden to public. Null when never public or published before this column existed.
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public List<RoomPriceTierRow> PriceTiers { get; init; } = [];

    public RentalRoom Visibility() => new(Id, RentalPropertyId, RoomNumber, Status, DeletedAt != null, IsPublished: IsPublished);
}

internal sealed class RoomPriceTierRow
{
    public Guid RoomId { get; init; }
    public int OccupantCount { get; init; }
    public decimal MonthlyRent { get; set; }
}

internal sealed class PropertyPolicyRow
{
    public Guid RentalPropertyId { get; init; }
    public short MinRentalMonths { get; set; }
    public short? MaxRentalMonths { get; set; }
    public RentalDepositMode DepositMode { get; set; }
    public short? DepositMonths { get; set; }
    public decimal? DepositAmount { get; set; }
    public short PaymentDay { get; set; }
    public Guid ContractTemplateId { get; set; }
}

internal sealed class ContractTemplateRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string TemplateObjectKey { get; init; } = "";
    public bool IsActive { get; init; }
}

internal sealed class BillingServiceTypeRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string IconKey { get; init; } = "";
    public string? MeterUnit { get; init; }
    public bool IsActive { get; init; }
}

internal enum AmenityScope
{
    Property,
    Room,
    Both
}

internal static class AmenityScopes
{
    /// <summary>Whether an amenity with this scope can be attached at the given level.</summary>
    public static bool Allows(this AmenityScope scope, AmenityScope level) => scope == AmenityScope.Both || scope == level;
}

internal sealed class AmenityRow
{
    public const int MaximumNameLength = 100;
    // Smaller ids belong to the amenities of CreateAmenities.
    public const int FirstGeneratedId = 1000;
    // Marks an icon key that names no stored file.
    public const string IconPrefix = "builtin/amenities/";

    public int Id { get; init; }
    public string Name { get; set; } = "";
    public AmenityScope Scope { get; set; }
    public string IconKey { get; init; } = "";
    public bool IsActive { get; set; }
}

internal sealed class PropertyAmenityRow
{
    public Guid RentalPropertyId { get; init; }
    public int AmenityId { get; init; }
}

/// <summary>Only what belongs to the room itself. The amenities of its property are added when reading.</summary>
internal sealed class RoomAmenityRow
{
    public Guid RoomId { get; init; }
    public int AmenityId { get; init; }
}

internal sealed class PropertyServicePriceRow
{
    public Guid RentalPropertyId { get; init; }
    public Guid ServiceTypeId { get; init; }
    public ServicePricing PricingUnit { get; init; }
    public decimal UnitPrice { get; init; }
    public DateOnly EffectiveFrom { get; init; }
    public DateOnly? EffectiveTo { get; set; }
    public ServicePricePublicationRow? Publication { get; init; }

    public ServicePriceVersion ToDomain() => new(RentalPropertyId, ServiceTypeId, UnitPrice, EffectiveFrom,
        EffectiveTo, Publication?.PublishedAt, PricingUnit);
}

internal sealed class ServicePricePublicationRow
{
    public Guid RentalPropertyId { get; init; }
    public Guid ServiceTypeId { get; init; }
    public DateOnly EffectiveFrom { get; init; }
    public DateTimeOffset PublishedAt { get; init; }
}

internal sealed class ListingMediaRow
{
    public Guid Id { get; init; }
    public Guid? RentalPropertyId { get; init; }
    public Guid? RoomId { get; init; }
    public string ObjectKey { get; init; } = "";
    public ListingMediaType MediaType { get; init; }
    public bool IsCover { get; set; }
}
