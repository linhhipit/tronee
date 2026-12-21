using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class CreatePropertyFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdministrativeProvinces",
                columns: table => new
                {
                    Code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdministrativeProvinces", x => x.Code);
                    table.CheckConstraint("CK_AdministrativeProvinces_Names", "btrim(\"Code\") <> '' AND btrim(\"Name\") <> ''");
                });

            migrationBuilder.CreateTable(
                name: "BillingServiceTypes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    IconKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    MeterUnit = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingServiceTypes", x => x.Id);
                    table.CheckConstraint("CK_BillingServiceTypes_Metadata", "btrim(\"Name\") <> '' AND btrim(\"IconKey\") <> '' AND (\"MeterUnit\" IS NULL OR btrim(\"MeterUnit\") <> '')");
                });

            migrationBuilder.CreateTable(
                name: "ContractTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    TemplateObjectKey = table.Column<string>(type: "text", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractTemplates", x => x.Id);
                    table.CheckConstraint("CK_ContractTemplates_Metadata", "btrim(\"Name\") <> '' AND btrim(\"TemplateObjectKey\") <> ''");
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyTypes",
                columns: table => new
                {
                    Code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RentalMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyTypes", x => x.Code);
                    table.CheckConstraint("CK_RentalPropertyTypes_Values", "btrim(\"Code\") <> '' AND btrim(\"Name\") <> '' AND \"RentalMode\" IN ('ByRoom', 'WholeProperty')");
                });

            migrationBuilder.CreateTable(
                name: "AdministrativeWards",
                columns: table => new
                {
                    Code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ProvinceCode = table.Column<string>(type: "character varying(20)", nullable: false),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdministrativeWards", x => x.Code);
                    table.CheckConstraint("CK_AdministrativeWards_Names", "btrim(\"Code\") <> '' AND btrim(\"Name\") <> ''");
                    table.ForeignKey(
                        name: "FK_AdministrativeWards_AdministrativeProvinces_ProvinceCode",
                        column: x => x.ProvinceCode,
                        principalTable: "AdministrativeProvinces",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalProperties",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyTypeCode = table.Column<string>(type: "character varying(40)", nullable: false),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    RulesText = table.Column<string>(type: "text", nullable: true),
                    AddressLine = table.Column<string>(type: "text", nullable: false),
                    WardCode = table.Column<string>(type: "character varying(20)", nullable: false),
                    Latitude = table.Column<decimal>(type: "numeric(10,7)", precision: 10, scale: 7, nullable: false),
                    Longitude = table.Column<decimal>(type: "numeric(10,7)", precision: 10, scale: 7, nullable: false),
                    RejectedReason = table.Column<string>(type: "text", nullable: true),
                    ReviewedByAdminId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "Pending"),
                    MonthlyRent = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalProperties", x => x.Id);
                    table.UniqueConstraint("AK_RentalProperties_Id_OwnerUserId", x => new { x.Id, x.OwnerUserId });
                    table.CheckConstraint("CK_RentalProperties_Coordinates", " \"Latitude\" BETWEEN -90 AND 90 AND \"Longitude\" BETWEEN -180 AND 180");
                    table.CheckConstraint("CK_RentalProperties_Decision", "(\"Status\" = 'Pending' AND \"ReviewedByAdminId\" IS NULL AND \"ReviewedAt\" IS NULL AND \"RejectedReason\" IS NULL)\nOR (\"Status\" = 'Rejected' AND \"ReviewedByAdminId\" IS NOT NULL AND \"ReviewedAt\" IS NOT NULL\n    AND \"RejectedReason\" IS NOT NULL AND btrim(\"RejectedReason\") <> '')\nOR (\"Status\" IN ('Hidden', 'Published') AND \"ReviewedByAdminId\" IS NOT NULL\n    AND \"ReviewedAt\" IS NOT NULL AND \"RejectedReason\" IS NULL)");
                    table.CheckConstraint("CK_RentalProperties_Description", "btrim(\"Name\") <> '' AND btrim(\"Description\") <> '' AND btrim(\"AddressLine\") <> ''");
                    table.CheckConstraint("CK_RentalProperties_MonthlyRent", " \"MonthlyRent\" IS NULL OR \"MonthlyRent\" > 0");
                    table.ForeignKey(
                        name: "FK_RentalProperties_AdministrativeWards_WardCode",
                        column: x => x.WardCode,
                        principalTable: "AdministrativeWards",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalProperties_AuthUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalProperties_AuthUsers_ReviewedByAdminId",
                        column: x => x.ReviewedByAdminId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalProperties_RentalPropertyTypes_PropertyTypeCode",
                        column: x => x.PropertyTypeCode,
                        principalTable: "RentalPropertyTypes",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicantCapacity = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyEvidence", x => x.Id);
                    table.UniqueConstraint("AK_RentalPropertyEvidence_RentalPropertyId_Id", x => new { x.RentalPropertyId, x.Id });
                    table.CheckConstraint("CK_RentalPropertyEvidence_Capacity", " \"ApplicantCapacity\" IN ('Owner', 'AuthorizedRepresentative', 'Sublessor')");
                    table.ForeignKey(
                        name: "FK_RentalPropertyEvidence_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyPolicies",
                columns: table => new
                {
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    MinRentalMonths = table.Column<short>(type: "smallint", nullable: false),
                    MaxRentalMonths = table.Column<short>(type: "smallint", nullable: true),
                    DepositMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DepositMonths = table.Column<short>(type: "smallint", nullable: true),
                    DepositAmount = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: true),
                    PaymentDay = table.Column<short>(type: "smallint", nullable: false),
                    ContractTemplateId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyPolicies", x => x.RentalPropertyId);
                    table.CheckConstraint("CK_RentalPropertyPolicies_Terms", "\"MinRentalMonths\" > 0 AND (\"MaxRentalMonths\" IS NULL OR \"MaxRentalMonths\" >= \"MinRentalMonths\")\nAND \"PaymentDay\" BETWEEN 1 AND 28\nAND ((\"DepositMode\" = 'ByRentMonths' AND \"DepositMonths\" IS NOT NULL AND \"DepositMonths\" > 0 AND \"DepositAmount\" IS NULL)\n  OR (\"DepositMode\" = 'FixedAmount' AND \"DepositMonths\" IS NULL AND \"DepositAmount\" IS NOT NULL AND \"DepositAmount\" > 0))");
                    table.ForeignKey(
                        name: "FK_RentalPropertyPolicies_ContractTemplates_ContractTemplateId",
                        column: x => x.ContractTemplateId,
                        principalTable: "ContractTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalPropertyPolicies_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyServicePrices",
                columns: table => new
                {
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServiceTypeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EffectiveFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    PricingUnit = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    UnitPrice = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    EffectiveTo = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyServicePrices", x => new { x.RentalPropertyId, x.ServiceTypeId, x.EffectiveFrom });
                    table.CheckConstraint("CK_RentalPropertyServicePrices_Values", "\"UnitPrice\" > 0 AND (\"EffectiveTo\" IS NULL OR \"EffectiveTo\" > \"EffectiveFrom\")\nAND \"PricingUnit\" IN ('MeterReading', 'PerMonth', 'PerPersonPerMonth')");
                    table.ForeignKey(
                        name: "FK_RentalPropertyServicePrices_BillingServiceTypes_ServiceType~",
                        column: x => x.ServiceTypeId,
                        principalTable: "BillingServiceTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalPropertyServicePrices_RentalProperties_RentalProperty~",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Rooms",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    RoomNumber = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Floor = table.Column<int>(type: "integer", nullable: false),
                    AreaM2 = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: false),
                    MaxOccupants = table.Column<int>(type: "integer", nullable: false),
                    PricingMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    MonthlyRent = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "Hidden"),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Rooms", x => x.Id);
                    table.CheckConstraint("CK_Rooms_Values", "btrim(\"RoomNumber\") <> '' AND \"AreaM2\" > 0 AND \"MaxOccupants\" > 0\nAND \"Status\" IN ('Hidden', 'Available', 'Reserved', 'Occupied', 'Maintenance')\nAND ((\"PricingMode\" = 'ByOccupancy' AND \"MonthlyRent\" IS NULL)\n  OR (\"PricingMode\" = 'Fixed' AND ((\"MonthlyRent\" IS NULL AND \"Status\" = 'Hidden') OR \"MonthlyRent\" > 0)\n      AND (\"Status\" = 'Hidden' OR \"MonthlyRent\" IS NOT NULL)))");
                    table.ForeignKey(
                        name: "FK_Rooms_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyApplications",
                columns: table => new
                {
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Submission = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyApplications", x => x.RentalPropertyId);
                    table.CheckConstraint("CK_RentalPropertyApplications_Values", " \"Version\" BETWEEN 1 AND 9007199254740991 AND \"Submission\" IN ('FirstProperty', 'AdditionalProperty')");
                    table.ForeignKey(
                        name: "FK_RentalPropertyApplications_RentalProperties_RentalPropertyI~",
                        columns: x => new { x.RentalPropertyId, x.OwnerUserId },
                        principalTable: "RentalProperties",
                        principalColumns: new[] { "Id", "OwnerUserId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalPropertyApplications_RentalPropertyEvidence_RentalPro~",
                        columns: x => new { x.RentalPropertyId, x.EvidenceId },
                        principalTable: "RentalPropertyEvidence",
                        principalColumns: new[] { "RentalPropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyLegalDocuments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ObjectKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    UploadedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyLegalDocuments", x => x.Id);
                    table.CheckConstraint("CK_RentalPropertyLegalDocuments_Metadata", "btrim(\"DocumentType\") <> '' AND btrim(\"ObjectKey\") <> ''");
                    table.ForeignKey(
                        name: "FK_RentalPropertyLegalDocuments_RentalPropertyEvidence_Evidenc~",
                        column: x => x.EvidenceId,
                        principalTable: "RentalPropertyEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyReviewDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    ExceptionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Approved = table.Column<bool>(type: "boolean", nullable: false),
                    EvidenceCheck = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AuthorityConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                    NotificationStaged = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyReviewDecisions", x => x.Id);
                    table.CheckConstraint("CK_RentalPropertyReviewDecisions_ExceptionReason", "CASE WHEN \"Approved\" AND \"EvidenceCheck\" IN ('RequiresManualReview', 'ManuallyCleared')\n    THEN \"ExceptionReason\" IS NOT NULL AND btrim(\"ExceptionReason\") <> ''\n    ELSE \"ExceptionReason\" IS NULL\nEND");
                    table.CheckConstraint("CK_RentalPropertyReviewDecisions_Reason", "btrim(\"Reason\") <> ''");
                    table.ForeignKey(
                        name: "FK_RentalPropertyReviewDecisions_AuthUsers_ReviewerId",
                        column: x => x.ReviewerId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalPropertyReviewDecisions_RentalPropertyEvidence_Rental~",
                        columns: x => new { x.RentalPropertyId, x.EvidenceId },
                        principalTable: "RentalPropertyEvidence",
                        principalColumns: new[] { "RentalPropertyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalPropertyServicePricePublications",
                columns: table => new
                {
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServiceTypeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EffectiveFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalPropertyServicePricePublications", x => new { x.RentalPropertyId, x.ServiceTypeId, x.EffectiveFrom });
                    table.ForeignKey(
                        name: "FK_RentalPropertyServicePricePublications_RentalPropertyServic~",
                        columns: x => new { x.RentalPropertyId, x.ServiceTypeId, x.EffectiveFrom },
                        principalTable: "RentalPropertyServicePrices",
                        principalColumns: new[] { "RentalPropertyId", "ServiceTypeId", "EffectiveFrom" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RoomPriceTiers",
                columns: table => new
                {
                    RoomId = table.Column<Guid>(type: "uuid", nullable: false),
                    OccupantCount = table.Column<int>(type: "integer", nullable: false),
                    MonthlyRent = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RoomPriceTiers", x => new { x.RoomId, x.OccupantCount });
                    table.CheckConstraint("CK_RoomPriceTiers_Values", " \"OccupantCount\" > 0 AND \"MonthlyRent\" > 0");
                    table.ForeignKey(
                        name: "FK_RoomPriceTiers_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "RentalPropertyTypes",
                columns: new[] { "Code", "IsActive", "Name", "RentalMode" },
                values: new object[,]
                {
                    { "ENTIRE_HOUSE", true, "Nhà nguyên căn", "WholeProperty" },
                    { "ROOMING_HOUSE", true, "Khu trọ", "ByRoom" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_AdministrativeWards_ProvinceCode",
                table: "AdministrativeWards",
                column: "ProvinceCode");

            migrationBuilder.CreateIndex(
                name: "IX_ContractTemplates_TemplateObjectKey",
                table: "ContractTemplates",
                column: "TemplateObjectKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RentalProperties_OwnerUserId",
                table: "RentalProperties",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_RentalProperties_PropertyTypeCode",
                table: "RentalProperties",
                column: "PropertyTypeCode");

            migrationBuilder.CreateIndex(
                name: "IX_RentalProperties_ReviewedByAdminId",
                table: "RentalProperties",
                column: "ReviewedByAdminId");

            migrationBuilder.CreateIndex(
                name: "IX_RentalProperties_Status_CreatedAt_Id",
                table: "RentalProperties",
                columns: new[] { "Status", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_RentalProperties_WardCode",
                table: "RentalProperties",
                column: "WardCode");

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyApplications_FirstOwner",
                table: "RentalPropertyApplications",
                column: "OwnerUserId",
                unique: true,
                filter: " \"Submission\" = 'FirstProperty'");

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyApplications_RentalPropertyId_EvidenceId",
                table: "RentalPropertyApplications",
                columns: new[] { "RentalPropertyId", "EvidenceId" });

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyApplications_RentalPropertyId_OwnerUserId",
                table: "RentalPropertyApplications",
                columns: new[] { "RentalPropertyId", "OwnerUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyLegalDocuments_EvidenceId_ObjectKey",
                table: "RentalPropertyLegalDocuments",
                columns: new[] { "EvidenceId", "ObjectKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyPolicies_ContractTemplateId",
                table: "RentalPropertyPolicies",
                column: "ContractTemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyReviewDecisions_EvidenceId",
                table: "RentalPropertyReviewDecisions",
                column: "EvidenceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyReviewDecisions_RentalPropertyId_EvidenceId",
                table: "RentalPropertyReviewDecisions",
                columns: new[] { "RentalPropertyId", "EvidenceId" });

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyReviewDecisions_ReviewerId",
                table: "RentalPropertyReviewDecisions",
                column: "ReviewerId");

            migrationBuilder.CreateIndex(
                name: "IX_RentalPropertyServicePrices_ServiceTypeId",
                table: "RentalPropertyServicePrices",
                column: "ServiceTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_RentalPropertyId",
                table: "Rooms",
                column: "RentalPropertyId");

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "IX_Rooms_ActiveNumber" ON "Rooms" ("RentalPropertyId", lower(btrim("RoomNumber")))
                WHERE "DeletedAt" IS NULL;
                CREATE UNIQUE INDEX "IX_BillingServiceTypes_NormalizedName"
                ON "BillingServiceTypes" (lower(regexp_replace(btrim("Name"), '[[:space:]]+', ' ', 'g')));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RentalPropertyApplications");

            migrationBuilder.DropTable(
                name: "RentalPropertyLegalDocuments");

            migrationBuilder.DropTable(
                name: "RentalPropertyPolicies");

            migrationBuilder.DropTable(
                name: "RentalPropertyReviewDecisions");

            migrationBuilder.DropTable(
                name: "RentalPropertyServicePricePublications");

            migrationBuilder.DropTable(
                name: "RoomPriceTiers");

            migrationBuilder.DropTable(
                name: "ContractTemplates");

            migrationBuilder.DropTable(
                name: "RentalPropertyEvidence");

            migrationBuilder.DropTable(
                name: "RentalPropertyServicePrices");

            migrationBuilder.DropTable(
                name: "Rooms");

            migrationBuilder.DropTable(
                name: "BillingServiceTypes");

            migrationBuilder.DropTable(
                name: "RentalProperties");

            migrationBuilder.DropTable(
                name: "AdministrativeWards");

            migrationBuilder.DropTable(
                name: "RentalPropertyTypes");

            migrationBuilder.DropTable(
                name: "AdministrativeProvinces");
        }
    }
}
