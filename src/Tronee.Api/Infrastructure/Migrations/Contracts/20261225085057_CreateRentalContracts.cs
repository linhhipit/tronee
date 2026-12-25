using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class CreateRentalContracts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RentalContracts",
                columns: table => new
                {
                    RentalRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrimaryTenantUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    MonthlyRent = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    PaymentDay = table.Column<short>(type: "smallint", nullable: false),
                    OccupantCount = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SigningDeadlineAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DocumentIssueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DocumentIssueEscalated = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalContracts", x => x.RentalRequestId);
                    table.CheckConstraint("CK_RentalContracts_Status", "\"Status\" IN ('Preparing', 'PendingSignatures', 'Signed', 'Active', 'AwaitingHandover', 'AwaitingSettlement',\n    'Completed', 'SigningExpired')\nAND (\"Status\" = 'Preparing') = (\"SigningDeadlineAt\" IS NULL)\nAND (\"DocumentIssueAt\" IS NOT NULL OR NOT \"DocumentIssueEscalated\")\nAND \"UpdatedAt\" >= \"CreatedAt\"");
                    table.CheckConstraint("CK_RentalContracts_Terms", "\"EndDate\" > \"StartDate\" AND \"MonthlyRent\" > 0 AND \"PaymentDay\" BETWEEN 1 AND 28 AND \"OccupantCount\" > 0");
                    table.ForeignKey(
                        name: "FK_RentalContracts_AuthUsers_PrimaryTenantUserId",
                        column: x => x.PrimaryTenantUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalContracts_RentalRequests_RentalRequestId",
                        column: x => x.RentalRequestId,
                        principalTable: "RentalRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractFiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileKind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ObjectKey = table.Column<string>(type: "text", nullable: false),
                    Sha256Hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractFiles", x => x.Id);
                    table.CheckConstraint("CK_ContractFiles_Values", "\"FileKind\" IN ('SigningOriginal', 'FullySigned') AND btrim(\"ObjectKey\") <> '' AND octet_length(\"Sha256Hash\") = 32");
                    table.ForeignKey(
                        name: "FK_ContractFiles_RentalContracts_RentalContractId",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractSigningSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SigningOriginalFileId = table.Column<Guid>(type: "uuid", nullable: false),
                    FullySignedFileId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    FirstIssueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractSigningSessions", x => x.Id);
                    table.CheckConstraint("CK_ContractSigningSessions_Status", "\"Status\" IN ('DocumentRecovery', 'AwaitingSignatures', 'VerifyingSignatures', 'Finalizing', 'OperationalReview',\n    'Completed', 'Expired')\nAND (\"Status\" = 'Completed') = (\"FullySignedFileId\" IS NOT NULL)\nAND \"FullySignedFileId\" IS DISTINCT FROM \"SigningOriginalFileId\"");
                    table.ForeignKey(
                        name: "FK_ContractSigningSessions_ContractFiles_FullySignedFileId",
                        column: x => x.FullySignedFileId,
                        principalTable: "ContractFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractSigningSessions_ContractFiles_SigningOriginalFileId",
                        column: x => x.SigningOriginalFileId,
                        principalTable: "ContractFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractSignatures",
                columns: table => new
                {
                    SigningSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SignerParty = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SignerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    SignedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractSignatures", x => new { x.SigningSessionId, x.SignerParty });
                    table.CheckConstraint("CK_ContractSignatures_Party", "\"SignerParty\" IN ('Tenant', 'Landlord', 'IncomingTenant')");
                    table.ForeignKey(
                        name: "FK_ContractSignatures_AuthUsers_SignerUserId",
                        column: x => x.SignerUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractSignatures_ContractSigningSessions_SigningSessionId",
                        column: x => x.SigningSessionId,
                        principalTable: "ContractSigningSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContractFiles_ObjectKey",
                table: "ContractFiles",
                column: "ObjectKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ContractFiles_RentalContractId",
                table: "ContractFiles",
                column: "RentalContractId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractSignatures_SignerUserId",
                table: "ContractSignatures",
                column: "SignerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractSigningSessions_FullySignedFileId",
                table: "ContractSigningSessions",
                column: "FullySignedFileId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ContractSigningSessions_SigningOriginalFileId",
                table: "ContractSigningSessions",
                column: "SigningOriginalFileId");

            migrationBuilder.CreateIndex(
                name: "IX_RentalContracts_PrimaryTenantUserId",
                table: "RentalContracts",
                column: "PrimaryTenantUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContractSignatures");

            migrationBuilder.DropTable(
                name: "ContractSigningSessions");

            migrationBuilder.DropTable(
                name: "ContractFiles");

            migrationBuilder.DropTable(
                name: "RentalContracts");
        }
    }
}
