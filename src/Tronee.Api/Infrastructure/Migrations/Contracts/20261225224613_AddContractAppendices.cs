using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class AddContractAppendices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "RentalContractId",
                table: "ContractFiles",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "ContractAppendixId",
                table: "ContractFiles",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ContractAppendices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    EffectiveDate = table.Column<DateOnly>(type: "date", nullable: false),
                    NewEndDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractAppendices", x => x.Id);
                    table.CheckConstraint("CK_ContractAppendices_SigningClosed", " \"Status\" IN ('Draft', 'Cancelled') ");
                    table.CheckConstraint("CK_ContractAppendices_Status", "\"Status\" IN ('Draft', 'PendingSignatures', 'AwaitingDocument', 'Signed', 'Applied', 'Cancelled', 'Withdrawn',\n    'Declined', 'Conflict')");
                    table.ForeignKey(
                        name: "FK_ContractAppendices_AuthUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractAppendices_AuthUsers_TenantUserId",
                        column: x => x.TenantUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractAppendices_RentalContracts_RentalContractId",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractOccupants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MoveInDate = table.Column<DateOnly>(type: "date", nullable: false),
                    MoveOutDate = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractOccupants", x => x.Id);
                    table.CheckConstraint("CK_ContractOccupants_Dates", "\"MoveOutDate\" > \"MoveInDate\"");
                    table.ForeignKey(
                        name: "FK_ContractOccupants_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractOccupants_RentalContracts_RentalContractId",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ContractAppendixChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ContractAppendixId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChangeKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    OldValue = table.Column<string>(type: "jsonb", nullable: true),
                    NewValue = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractAppendixChanges", x => x.Id);
                    table.CheckConstraint("CK_ContractAppendixChanges_Values", "\"ChangeKey\" IN ('MonthlyRent', 'PaymentDay', 'EndDate', 'OccupantCount', 'Rules', 'Occupant', 'PrimaryTenant', 'TransferTerms')\nAND \"OldValue\" IS DISTINCT FROM \"NewValue\"\nAND COALESCE(jsonb_typeof(\"OldValue\") <> 'null', true) AND COALESCE(jsonb_typeof(\"NewValue\") <> 'null', true)");
                    table.ForeignKey(
                        name: "FK_ContractAppendixChanges_ContractAppendices_ContractAppendix~",
                        column: x => x.ContractAppendixId,
                        principalTable: "ContractAppendices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContractFiles_ContractAppendixId",
                table: "ContractFiles",
                column: "ContractAppendixId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContractFiles_Owner",
                table: "ContractFiles",
                sql: "(\"RentalContractId\" IS NULL) <> (\"ContractAppendixId\" IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendices_CreatedByUserId",
                table: "ContractAppendices",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendices_Due",
                table: "ContractAppendices",
                column: "EffectiveDate",
                filter: "\"Status\" = 'Signed'");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendices_RentalContractId",
                table: "ContractAppendices",
                column: "RentalContractId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendices_TenantUserId",
                table: "ContractAppendices",
                column: "TenantUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendixChanges_ContractAppendixId",
                table: "ContractAppendixChanges",
                column: "ContractAppendixId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractAppendixChanges_OnePerTerm",
                table: "ContractAppendixChanges",
                columns: new[] { "ContractAppendixId", "ChangeKey" },
                unique: true,
                filter: "\"ChangeKey\" <> 'Occupant'");

            migrationBuilder.CreateIndex(
                name: "IX_ContractOccupants_RentalContractId",
                table: "ContractOccupants",
                column: "RentalContractId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractOccupants_UserId",
                table: "ContractOccupants",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_ContractFiles_ContractAppendices_ContractAppendixId",
                table: "ContractFiles",
                column: "ContractAppendixId",
                principalTable: "ContractAppendices",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The earlier schema has no place for these rows, so they must be moved or removed by hand first.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM "ContractAppendices") OR EXISTS (SELECT FROM "ContractOccupants") THEN
                        RAISE EXCEPTION 'Cannot remove the appendix tables: they still hold appendices or occupants.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ContractFiles_ContractAppendices_ContractAppendixId",
                table: "ContractFiles");

            migrationBuilder.DropTable(
                name: "ContractAppendixChanges");

            migrationBuilder.DropTable(
                name: "ContractOccupants");

            migrationBuilder.DropTable(
                name: "ContractAppendices");

            migrationBuilder.DropIndex(
                name: "IX_ContractFiles_ContractAppendixId",
                table: "ContractFiles");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContractFiles_Owner",
                table: "ContractFiles");

            migrationBuilder.DropColumn(
                name: "ContractAppendixId",
                table: "ContractFiles");

            migrationBuilder.AlterColumn<Guid>(
                name: "RentalContractId",
                table: "ContractFiles",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
