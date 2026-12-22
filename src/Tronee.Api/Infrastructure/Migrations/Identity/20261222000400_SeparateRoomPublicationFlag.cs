using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class SeparateRoomPublicationFlag : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Rooms_Values",
                table: "Rooms");

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "Rooms",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Available",
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20,
                oldDefaultValue: "Hidden");

            migrationBuilder.AddColumn<bool>(
                name: "IsPublished",
                table: "Rooms",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "Rooms"
                SET "IsPublished" = CASE WHEN "Status" = 'Hidden' THEN false ELSE true END,
                    "Status" = CASE WHEN "Status" = 'Hidden' THEN 'Available' ELSE "Status" END;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Rooms_Values",
                table: "Rooms",
                sql: "btrim(\"RoomNumber\") <> '' AND \"AreaM2\" > 0 AND \"MaxOccupants\" > 0\nAND \"Status\" IN ('Available', 'Reserved', 'Occupied', 'Maintenance')\nAND ((\"PricingMode\" = 'ByOccupancy' AND \"MonthlyRent\" IS NULL)\n  OR (\"PricingMode\" = 'Fixed' AND ((\"MonthlyRent\" IS NULL AND NOT \"IsPublished\") OR \"MonthlyRent\" > 0)\n      AND (NOT \"IsPublished\" OR \"MonthlyRent\" IS NOT NULL)))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Rooms_Values",
                table: "Rooms");

            migrationBuilder.Sql("""
                UPDATE "Rooms"
                SET "Status" = 'Hidden'
                WHERE NOT "IsPublished" AND ("Status" = 'Available' OR "MonthlyRent" IS NULL);
                """);

            migrationBuilder.DropColumn(
                name: "IsPublished",
                table: "Rooms");

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "Rooms",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Hidden",
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20,
                oldDefaultValue: "Available");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Rooms_Values",
                table: "Rooms",
                sql: "btrim(\"RoomNumber\") <> '' AND \"AreaM2\" > 0 AND \"MaxOccupants\" > 0\nAND \"Status\" IN ('Hidden', 'Available', 'Reserved', 'Occupied', 'Maintenance')\nAND ((\"PricingMode\" = 'ByOccupancy' AND \"MonthlyRent\" IS NULL)\n  OR (\"PricingMode\" = 'Fixed' AND ((\"MonthlyRent\" IS NULL AND \"Status\" = 'Hidden') OR \"MonthlyRent\" > 0)\n      AND (\"Status\" = 'Hidden' OR \"MonthlyRent\" IS NOT NULL)))");
        }
    }
}
