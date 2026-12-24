using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class CreateKycTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IdentityDocumentClaims",
                columns: table => new
                {
                    DocumentFingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityDocumentClaims", x => x.DocumentFingerprint);
                    table.UniqueConstraint("AK_IdentityDocumentClaims_UserId_DocumentFingerprint", x => new { x.UserId, x.DocumentFingerprint });
                    table.CheckConstraint("CK_IdentityDocumentClaims_Fingerprint", "octet_length(\"DocumentFingerprint\") > 0");
                    table.ForeignKey(
                        name: "FK_IdentityDocumentClaims_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KycSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ProviderSessionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KycSessions", x => x.Id);
                    table.CheckConstraint("CK_KycSessions_Status", "\"Status\" IN ('Starting', 'InProgress', 'NeedsReview', 'Succeeded', 'Failed', 'Cancelled', 'Expired')");
                    table.CheckConstraint("CK_KycSessions_Times", "(\"ExpiresAt\" IS NULL OR \"ExpiresAt\" > \"StartedAt\")\nAND (\"CompletedAt\" IS NULL OR \"CompletedAt\" >= \"StartedAt\")\nAND ((\"Status\" IN ('Starting', 'InProgress', 'NeedsReview') AND \"CompletedAt\" IS NULL)\n     OR (\"Status\" IN ('Succeeded', 'Failed', 'Cancelled', 'Expired') AND \"CompletedAt\" IS NOT NULL))");
                    table.CheckConstraint("CK_KycSessions_Values", "btrim(\"Provider\") <> ''\nAND (\"ProviderSessionId\" IS NULL OR btrim(\"ProviderSessionId\") <> '')");
                    table.ForeignKey(
                        name: "FK_KycSessions_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "UserIdentities",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ProviderReference = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    LegalName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    DocumentType = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    IssuingCountry = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    DocumentNumberCiphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    DocumentEncryptionKeyId = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    DocumentFingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    DocumentExpiresOn = table.Column<DateOnly>(type: "date", nullable: false),
                    VerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserIdentities", x => x.UserId);
                    table.CheckConstraint("CK_UserIdentities_RevokedAt", "\"RevokedAt\" IS NULL OR \"RevokedAt\" >= \"VerifiedAt\"");
                    table.CheckConstraint("CK_UserIdentities_Values", "btrim(\"Provider\") <> ''\nAND btrim(\"ProviderReference\") <> ''\nAND btrim(\"LegalName\") <> ''\nAND btrim(\"DocumentType\") <> ''\nAND char_length(\"IssuingCountry\") = 2\nAND \"IssuingCountry\" = upper(\"IssuingCountry\")\nAND octet_length(\"DocumentNumberCiphertext\") > 0\nAND btrim(\"DocumentEncryptionKeyId\") <> ''\nAND octet_length(\"DocumentFingerprint\") > 0");
                    table.ForeignKey(
                        name: "FK_UserIdentities_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_UserIdentities_IdentityDocumentClaims",
                        columns: x => new { x.UserId, x.DocumentFingerprint },
                        principalTable: "IdentityDocumentClaims",
                        principalColumns: new[] { "UserId", "DocumentFingerprint" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KycSessions_ActiveUser",
                table: "KycSessions",
                column: "UserId",
                unique: true,
                filter: "\"CompletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KycSessions_Provider_ProviderSessionId",
                table: "KycSessions",
                columns: new[] { "Provider", "ProviderSessionId" },
                unique: true,
                filter: "\"ProviderSessionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_UserIdentities_Provider_ProviderReference",
                table: "UserIdentities",
                columns: new[] { "Provider", "ProviderReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserIdentities_UserId_DocumentFingerprint",
                table: "UserIdentities",
                columns: new[] { "UserId", "DocumentFingerprint" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KycSessions");

            migrationBuilder.DropTable(
                name: "UserIdentities");

            migrationBuilder.DropTable(
                name: "IdentityDocumentClaims");
        }
    }
}
