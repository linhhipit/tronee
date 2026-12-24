using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Rental
{
    /// <inheritdoc />
    public partial class CreateRentalRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RentalRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RoomId = table.Column<Guid>(type: "uuid", nullable: true),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApplicantUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesiredStartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ExpectedEndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ExpectedOccupantCount = table.Column<int>(type: "integer", nullable: false),
                    MonthlyRentSnapshot = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    DepositAmountSnapshot = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    PaymentDaySnapshot = table.Column<short>(type: "smallint", nullable: false),
                    RulesTextSnapshot = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    RejectedReason = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalRequests", x => x.Id);
                    table.CheckConstraint("CK_RentalRequests_Status", "\"Status\" IN ('Pending', 'Accepted', 'Rejected', 'Cancelled', 'Expired')\nAND (\"Status\" = 'Rejected') = (\"RejectedReason\" IS NOT NULL)\nAND (\"RejectedReason\" IS NULL OR btrim(\"RejectedReason\") <> '')\nAND \"UpdatedAt\" >= \"CreatedAt\"");
                    table.CheckConstraint("CK_RentalRequests_Target", "(\"RoomId\" IS NULL) <> (\"RentalPropertyId\" IS NULL)");
                    table.CheckConstraint("CK_RentalRequests_Terms", "\"ExpectedEndDate\" > \"DesiredStartDate\" AND \"ExpectedOccupantCount\" > 0\nAND \"MonthlyRentSnapshot\" > 0 AND \"DepositAmountSnapshot\" > 0\nAND \"PaymentDaySnapshot\" BETWEEN 1 AND 28");
                    table.ForeignKey(
                        name: "FK_RentalRequests_AuthUsers_ApplicantUserId",
                        column: x => x.ApplicantUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalRequests_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RentalRequests_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RentalDeposits",
                columns: table => new
                {
                    RentalRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentDeadlineAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RentalDeposits", x => x.RentalRequestId);
                    table.CheckConstraint("CK_RentalDeposits_Values", "\"Status\" IN ('PendingPayment', 'Held', 'Expired', 'Cancelled', 'Settled')\nAND \"PaymentDeadlineAt\" > \"CreatedAt\" AND \"UpdatedAt\" >= \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_RentalDeposits_RentalRequests_RentalRequestId",
                        column: x => x.RentalRequestId,
                        principalTable: "RentalRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RentalDeposits_PendingDeadline",
                table: "RentalDeposits",
                column: "PaymentDeadlineAt",
                filter: " \"Status\" = 'PendingPayment'");

            migrationBuilder.CreateIndex(
                name: "IX_RentalRequests_ApplicantUserId_CreatedAt_Id",
                table: "RentalRequests",
                columns: new[] { "ApplicantUserId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_RentalRequests_PendingStart",
                table: "RentalRequests",
                column: "DesiredStartDate",
                filter: " \"Status\" = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_RentalRequests_RentalPropertyId_Status",
                table: "RentalRequests",
                columns: new[] { "RentalPropertyId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RentalRequests_RoomId_Status",
                table: "RentalRequests",
                columns: new[] { "RoomId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RentalDeposits");

            migrationBuilder.DropTable(
                name: "RentalRequests");
        }
    }
}
