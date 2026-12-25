using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Property;

internal static class PropertyPersistence
{
    public static void Configure(ModelBuilder model)
    {
        ConfigureCatalogs(model);
        ConfigureApplications(model);
        ConfigureRooms(model);
        ConfigureRentalSettings(model);
        ConfigureListingMedia(model);
        ConfigureAmenities(model);
        FavoriteListingRow.Configure(model);
    }

    private static void ConfigureCatalogs(ModelBuilder model)
    {
        var types = model.Entity<PropertyTypeRow>();
        types.ToTable("RentalPropertyTypes", table =>
            table.HasCheckConstraint("CK_RentalPropertyTypes_Values",
                """btrim("Code") <> '' AND btrim("Name") <> '' AND "RentalMode" IN ('ByRoom', 'WholeProperty')"""));
        types.HasKey(row => row.Code);
        types.Property(row => row.Code).HasMaxLength(40);
        types.Property(row => row.Name).HasMaxLength(100);
        types.Property(row => row.RentalMode).HasMaxLength(20);
        types.HasData(
            new PropertyTypeRow { Code = "ROOMING_HOUSE", Name = "Khu trọ", RentalMode = "ByRoom", IsActive = true },
            new PropertyTypeRow { Code = "ENTIRE_HOUSE", Name = "Nhà nguyên căn", RentalMode = "WholeProperty", IsActive = true });

        var provinces = model.Entity<ProvinceRow>();
        provinces.ToTable("AdministrativeProvinces", table => table.HasCheckConstraint(
            "CK_AdministrativeProvinces_Names", """btrim("Code") <> '' AND btrim("Name") <> ''"""));
        provinces.HasKey(row => row.Code);
        provinces.Property(row => row.Code).HasMaxLength(20);
        provinces.Property(row => row.Name).HasMaxLength(255);

        var wards = model.Entity<WardRow>();
        wards.ToTable("AdministrativeWards", table => table.HasCheckConstraint(
            "CK_AdministrativeWards_Names", """btrim("Code") <> '' AND btrim("Name") <> ''"""));
        wards.HasKey(row => row.Code);
        wards.Property(row => row.Code).HasMaxLength(20);
        wards.Property(row => row.Name).HasMaxLength(255);
        wards.HasOne(row => row.Province).WithMany().HasForeignKey(row => row.ProvinceCode).OnDelete(DeleteBehavior.Restrict);

        var templates = model.Entity<ContractTemplateRow>();
        templates.ToTable("ContractTemplates", table => table.HasCheckConstraint(
            "CK_ContractTemplates_Metadata", """btrim("Name") <> '' AND btrim("TemplateObjectKey") <> ''"""));
        templates.Property(row => row.Name).HasMaxLength(150);
        templates.HasIndex(row => row.TemplateObjectKey).IsUnique();

        var services = model.Entity<BillingServiceTypeRow>();
        services.ToTable("BillingServiceTypes", table => table.HasCheckConstraint(
            "CK_BillingServiceTypes_Metadata",
            """btrim("Name") <> '' AND btrim("IconKey") <> '' AND ("MeterUnit" IS NULL OR btrim("MeterUnit") <> '')"""));
        services.Property(row => row.Name).HasMaxLength(100);
        services.Property(row => row.IconKey).HasMaxLength(512);
        services.Property(row => row.MeterUnit).HasMaxLength(30);
    }

    private static void ConfigureApplications(ModelBuilder model)
    {
        var properties = model.Entity<PropertyRow>();
        properties.ToTable("RentalProperties", table =>
        {
            table.HasCheckConstraint("CK_RentalProperties_Description",
                """btrim("Name") <> '' AND btrim("Description") <> '' AND btrim("AddressLine") <> ''""");
            table.HasCheckConstraint("CK_RentalProperties_Coordinates",
                """ "Latitude" BETWEEN -90 AND 90 AND "Longitude" BETWEEN -180 AND 180""");
            table.HasCheckConstraint("CK_RentalProperties_MonthlyRent", """ "MonthlyRent" IS NULL OR "MonthlyRent" > 0""");
            table.HasCheckConstraint("CK_RentalProperties_Decision", """
                ("Status" = 'Pending' AND "ReviewedByAdminId" IS NULL AND "ReviewedAt" IS NULL AND "RejectedReason" IS NULL)
                OR ("Status" = 'Rejected' AND "ReviewedByAdminId" IS NOT NULL AND "ReviewedAt" IS NOT NULL
                    AND "RejectedReason" IS NOT NULL AND btrim("RejectedReason") <> '')
                OR ("Status" IN ('Hidden', 'Published') AND "ReviewedByAdminId" IS NOT NULL
                    AND "ReviewedAt" IS NOT NULL AND "RejectedReason" IS NULL)
                """);
        });
        properties.Property(row => row.Name).HasMaxLength(255);
        properties.Property(row => row.Latitude).HasPrecision(10, 7);
        properties.Property(row => row.Longitude).HasPrecision(10, 7);
        properties.Property(row => row.Status).HasConversion<string>().HasMaxLength(20).HasDefaultValue(PropertyStatus.Pending);
        properties.Property(row => row.MonthlyRent).HasPrecision(14, 2);
        properties.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        properties.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.ReviewedByAdminId).OnDelete(DeleteBehavior.Restrict);
        properties.HasOne(row => row.Type).WithMany().HasForeignKey(row => row.PropertyTypeCode).OnDelete(DeleteBehavior.Restrict);
        properties.HasOne<WardRow>().WithMany().HasForeignKey(row => row.WardCode).OnDelete(DeleteBehavior.Restrict);
        properties.HasIndex(row => new { row.Status, row.CreatedAt, row.Id });
        properties.HasAlternateKey(row => new { row.Id, row.OwnerUserId });

        var application = model.Entity<PropertyApplicationRow>();
        application.ToTable("RentalPropertyApplications", table =>
            table.HasCheckConstraint("CK_RentalPropertyApplications_Values",
                """ "Version" BETWEEN 1 AND 9007199254740991 AND "Submission" IN ('FirstProperty', 'AdditionalProperty')"""));
        application.HasKey(row => row.RentalPropertyId);
        application.Property(row => row.Submission).HasConversion<string>().HasMaxLength(20);
        application.HasIndex(row => row.OwnerUserId).IsUnique().HasFilter(""" "Submission" = 'FirstProperty'""")
            .HasDatabaseName("IX_RentalPropertyApplications_FirstOwner");
        application.HasOne<PropertyEvidenceRow>().WithMany().HasForeignKey(row => new { row.RentalPropertyId, row.EvidenceId })
            .HasPrincipalKey(row => new { row.RentalPropertyId, row.Id }).OnDelete(DeleteBehavior.Restrict);
        properties.HasOne(row => row.Application).WithOne()
            .HasForeignKey<PropertyApplicationRow>(row => new { row.RentalPropertyId, row.OwnerUserId })
            .HasPrincipalKey<PropertyRow>(row => new { row.Id, row.OwnerUserId }).OnDelete(DeleteBehavior.Restrict);

        var evidence = model.Entity<PropertyEvidenceRow>();
        evidence.ToTable("RentalPropertyEvidence", table =>
            table.HasCheckConstraint("CK_RentalPropertyEvidence_Capacity",
                """ "ApplicantCapacity" IN ('Owner', 'AuthorizedRepresentative', 'Sublessor')"""));
        evidence.Property(row => row.ApplicantCapacity).HasMaxLength(30);
        evidence.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);

        var documents = model.Entity<PropertyDocumentRow>();
        documents.ToTable("RentalPropertyLegalDocuments", table => table.HasCheckConstraint(
            "CK_RentalPropertyLegalDocuments_Metadata", """btrim("DocumentType") <> '' AND btrim("ObjectKey") <> ''"""));
        documents.Property(row => row.DocumentType).HasMaxLength(40);
        documents.Property(row => row.ObjectKey).HasMaxLength(512);
        documents.HasIndex(row => new { row.EvidenceId, row.ObjectKey }).IsUnique();
        evidence.HasMany(row => row.Documents).WithOne().HasForeignKey(row => row.EvidenceId).OnDelete(DeleteBehavior.Restrict);

        var decisions = model.Entity<PropertyDecisionRow>();
        decisions.ToTable("RentalPropertyReviewDecisions", table =>
        {
            table.HasCheckConstraint("CK_RentalPropertyReviewDecisions_Reason", """btrim("Reason") <> ''""");
            table.HasCheckConstraint("CK_RentalPropertyReviewDecisions_ExceptionReason", """
                CASE WHEN "Approved" AND "EvidenceCheck" IN ('RequiresManualReview', 'ManuallyCleared')
                    THEN "ExceptionReason" IS NOT NULL AND btrim("ExceptionReason") <> ''
                    ELSE "ExceptionReason" IS NULL
                END
                """);
        });
        decisions.Property(row => row.ExceptionReason).HasMaxLength(PropertyReviewPolicy.MaximumExceptionReasonLength);
        decisions.Property(row => row.EvidenceCheck).HasConversion<string>().HasMaxLength(30);
        decisions.HasOne<PropertyEvidenceRow>().WithMany().HasForeignKey(row => new { row.RentalPropertyId, row.EvidenceId })
            .HasPrincipalKey(row => new { row.RentalPropertyId, row.Id }).OnDelete(DeleteBehavior.Restrict);
        decisions.HasIndex(row => row.EvidenceId).IsUnique();
        decisions.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.ReviewerId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureRooms(ModelBuilder model)
    {
        var rooms = model.Entity<RoomRow>();
        rooms.ToTable("Rooms", table => table.HasCheckConstraint("CK_Rooms_Values", """
            btrim("RoomNumber") <> '' AND "AreaM2" > 0 AND "MaxOccupants" > 0
            AND "Status" IN ('Available', 'Reserved', 'Occupied', 'Maintenance')
            AND (("PricingMode" = 'ByOccupancy' AND "MonthlyRent" IS NULL)
              OR ("PricingMode" = 'Fixed' AND (("MonthlyRent" IS NULL AND NOT "IsPublished") OR "MonthlyRent" > 0)
                  AND (NOT "IsPublished" OR "MonthlyRent" IS NOT NULL)))
            """));
        rooms.Property(row => row.RoomNumber).HasMaxLength(50);
        rooms.Property(row => row.AreaM2).HasPrecision(8, 2);
        rooms.Property(row => row.MonthlyRent).HasPrecision(14, 2);
        rooms.Property(row => row.Status).HasConversion<string>().HasMaxLength(20).HasDefaultValue(RoomStatus.Available);
        rooms.Property(row => row.IsPublished).HasDefaultValue(false);
        rooms.Property(row => row.PricingMode).HasConversion<string>().HasMaxLength(20);
        rooms.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);

        var tiers = model.Entity<RoomPriceTierRow>();
        tiers.ToTable("RoomPriceTiers", table =>
            table.HasCheckConstraint("CK_RoomPriceTiers_Values", """ "OccupantCount" > 0 AND "MonthlyRent" > 0"""));
        tiers.HasKey(row => new { row.RoomId, row.OccupantCount });
        tiers.Property(row => row.MonthlyRent).HasPrecision(14, 2);
        rooms.HasMany(row => row.PriceTiers).WithOne().HasForeignKey(row => row.RoomId).OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureRentalSettings(ModelBuilder model)
    {
        var policy = model.Entity<PropertyPolicyRow>();
        policy.ToTable("RentalPropertyPolicies", table => table.HasCheckConstraint("CK_RentalPropertyPolicies_Terms", """
            "MinRentalMonths" > 0 AND ("MaxRentalMonths" IS NULL OR "MaxRentalMonths" >= "MinRentalMonths")
            AND "PaymentDay" BETWEEN 1 AND 28
            AND (("DepositMode" = 'ByRentMonths' AND "DepositMonths" IS NOT NULL AND "DepositMonths" > 0 AND "DepositAmount" IS NULL)
              OR ("DepositMode" = 'FixedAmount' AND "DepositMonths" IS NULL AND "DepositAmount" IS NOT NULL AND "DepositAmount" > 0))
            """));
        policy.HasKey(row => row.RentalPropertyId);
        policy.Property(row => row.DepositMode).HasConversion<string>().HasMaxLength(20);
        policy.Property(row => row.DepositAmount).HasPrecision(14, 2);
        policy.HasOne<PropertyRow>().WithOne().HasForeignKey<PropertyPolicyRow>(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        policy.HasOne<ContractTemplateRow>().WithMany().HasForeignKey(row => row.ContractTemplateId).OnDelete(DeleteBehavior.Restrict);

        var prices = model.Entity<PropertyServicePriceRow>();
        prices.ToTable("RentalPropertyServicePrices", table => table.HasCheckConstraint("CK_RentalPropertyServicePrices_Values", """
            "UnitPrice" > 0 AND ("EffectiveTo" IS NULL OR "EffectiveTo" > "EffectiveFrom")
            AND "PricingUnit" IN ('MeterReading', 'PerMonth', 'PerPersonPerMonth')
            """));
        prices.HasKey(row => new { row.RentalPropertyId, row.ServiceTypeId, row.EffectiveFrom });
        prices.Property(row => row.PricingUnit).HasConversion<string>().HasMaxLength(30);
        prices.Property(row => row.UnitPrice).HasPrecision(14, 2);
        prices.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        prices.HasOne<BillingServiceTypeRow>().WithMany().HasForeignKey(row => row.ServiceTypeId).OnDelete(DeleteBehavior.Restrict);
        var publications = model.Entity<ServicePricePublicationRow>();
        publications.ToTable("RentalPropertyServicePricePublications");
        publications.HasKey(row => new { row.RentalPropertyId, row.ServiceTypeId, row.EffectiveFrom });
        prices.HasOne(row => row.Publication).WithOne().HasForeignKey<ServicePricePublicationRow>(row =>
            new { row.RentalPropertyId, row.ServiceTypeId, row.EffectiveFrom }).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureAmenities(ModelBuilder model)
    {
        // The migration also adds a unique index on the normalized name, which EF cannot describe.
        var amenities = model.Entity<AmenityRow>();
        amenities.ToTable("Amenities", table => table.HasCheckConstraint("CK_Amenities_Values",
            """btrim("Name") <> '' AND btrim("IconKey") <> '' AND "Scope" IN ('Property', 'Room', 'Both')"""));
        amenities.Property(row => row.Id).UseIdentityByDefaultColumn()
            .HasIdentityOptions(startValue: AmenityRow.FirstGeneratedId);
        amenities.Property(row => row.Name).HasMaxLength(AmenityRow.MaximumNameLength);
        amenities.Property(row => row.Scope).HasConversion<string>().HasMaxLength(10);
        amenities.Property(row => row.IconKey).HasMaxLength(512);

        var shared = model.Entity<PropertyAmenityRow>();
        shared.ToTable("RentalPropertyAmenities");
        shared.HasKey(row => new { row.RentalPropertyId, row.AmenityId });
        shared.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        shared.HasOne<AmenityRow>().WithMany().HasForeignKey(row => row.AmenityId).OnDelete(DeleteBehavior.Restrict);

        var own = model.Entity<RoomAmenityRow>();
        own.ToTable("RoomAmenities");
        own.HasKey(row => new { row.RoomId, row.AmenityId });
        own.HasOne<RoomRow>().WithMany().HasForeignKey(row => row.RoomId).OnDelete(DeleteBehavior.Restrict);
        own.HasOne<AmenityRow>().WithMany().HasForeignKey(row => row.AmenityId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureListingMedia(ModelBuilder model)
    {
        var media = model.Entity<ListingMediaRow>();
        media.ToTable("ListingMedia", table =>
        {
            table.HasCheckConstraint("CK_ListingMedia_Owner",
                "(\"RentalPropertyId\" IS NOT NULL) <> (\"RoomId\" IS NOT NULL)");
            table.HasCheckConstraint("CK_ListingMedia_MediaType",
                "\"MediaType\" IN ('Image', 'Panorama360', 'Video')");
            table.HasCheckConstraint("CK_ListingMedia_ObjectKey",
                "btrim(\"ObjectKey\") <> ''");
            table.HasCheckConstraint("CK_ListingMedia_CoverImage",
                "NOT \"IsCover\" OR \"MediaType\" = 'Image'");
        });
        media.HasKey(row => row.Id);
        media.Property(row => row.MediaType).HasConversion<string>().HasMaxLength(20);
        media.Property(row => row.IsCover).HasDefaultValue(false);
        media.HasIndex(row => row.ObjectKey, "IX_ListingMedia_ObjectKey").IsUnique();
        media.HasIndex(row => row.RentalPropertyId, "IX_ListingMedia_PropertyCover").IsUnique()
            .HasFilter("\"RentalPropertyId\" IS NOT NULL AND \"IsCover\" = true");
        media.HasIndex(row => row.RoomId, "IX_ListingMedia_RoomCover").IsUnique()
            .HasFilter("\"RoomId\" IS NOT NULL AND \"IsCover\" = true");
        media.HasIndex(row => row.RentalPropertyId, "IX_ListingMedia_RentalPropertyId");
        media.HasIndex(row => row.RoomId, "IX_ListingMedia_RoomId");
        media.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId)
            .OnDelete(DeleteBehavior.Restrict);
        media.HasOne<RoomRow>().WithMany().HasForeignKey(row => row.RoomId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
