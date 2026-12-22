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

            // Fail-closed upgrade (Q04, D57-159):
            // 1. Legacy Published properties lacking a cover image, rental policy, or valid WholeProperty rent
            //    are set back to Hidden so landlords re-publish through the Q04 gate.
            // 2. Legacy Hidden rooms become Available + IsPublished=false.
            // 3. Non-Hidden rooms keep their operational Status and only receive IsPublished=true when
            //    they already satisfy Q04 (parent property Published, policy, room cover, and valid pricing).
            //    On upgrade from CreatePropertyFoundation, ListingMedia is empty so all rooms receive IsPublished=false.
            migrationBuilder.Sql("""
                UPDATE "RentalProperties" AS p
                SET "Status" = 'Hidden'
                WHERE p."Status" = 'Published'
                  AND (
                      NOT EXISTS (
                          SELECT 1 FROM "ListingMedia" AS m
                          WHERE m."RentalPropertyId" = p."Id"
                            AND m."MediaType" = 'Image'
                            AND m."IsCover" = true
                      )
                      OR NOT EXISTS (
                          SELECT 1 FROM "RentalPropertyPolicies" AS rp
                          WHERE rp."RentalPropertyId" = p."Id"
                      )
                      OR EXISTS (
                          SELECT 1 FROM "RentalPropertyTypes" AS t
                          WHERE t."Code" = p."PropertyTypeCode"
                            AND t."RentalMode" = 'WholeProperty'
                            AND (p."MonthlyRent" IS NULL OR p."MonthlyRent" <= 0)
                      )
                  );

                UPDATE "Rooms" AS r
                SET "IsPublished" = CASE
                        WHEN r."Status" = 'Hidden' THEN false
                        WHEN r."DeletedAt" IS NULL
                        AND EXISTS (
                            SELECT 1 FROM "RentalProperties" AS p
                            WHERE p."Id" = r."RentalPropertyId"
                              AND p."DeletedAt" IS NULL
                              AND p."Status" = 'Published'
                        )
                        AND EXISTS (
                            SELECT 1 FROM "RentalPropertyPolicies" AS rp
                            WHERE rp."RentalPropertyId" = r."RentalPropertyId"
                        )
                        AND EXISTS (
                            SELECT 1 FROM "ListingMedia" AS m
                            WHERE m."RoomId" = r."Id"
                              AND m."MediaType" = 'Image'
                              AND m."IsCover" = true
                        )
                        AND (
                            (r."PricingMode" = 'Fixed' AND r."MonthlyRent" IS NOT NULL AND r."MonthlyRent" > 0
                             AND NOT EXISTS (SELECT 1 FROM "RoomPriceTiers" AS pt WHERE pt."RoomId" = r."Id"))
                            OR (r."PricingMode" = 'ByOccupancy' AND r."MonthlyRent" IS NULL AND r."MaxOccupants" > 0
                                AND (SELECT count(DISTINCT pt."OccupantCount")
                                     FROM "RoomPriceTiers" AS pt
                                     WHERE pt."RoomId" = r."Id"
                                       AND pt."OccupantCount" BETWEEN 1 AND r."MaxOccupants"
                                       AND pt."MonthlyRent" > 0) = r."MaxOccupants"
                                AND NOT EXISTS (
                                     SELECT 1 FROM "RoomPriceTiers" AS pt
                                     WHERE pt."RoomId" = r."Id"
                                       AND (pt."OccupantCount" < 1 OR pt."OccupantCount" > r."MaxOccupants" OR pt."MonthlyRent" <= 0)))
                        ) THEN true
                        ELSE false
                    END,
                    "Status" = CASE WHEN r."Status" = 'Hidden' THEN 'Available' ELSE r."Status" END;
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

            // Controlled rollback guard (D57-159):
            // The legacy schema cannot represent a hidden room with non-Available operational status
            // (Reserved, Occupied, or Maintenance) for either Fixed or ByOccupancy pricing.
            // Recovery path before running Down: re-publish those rooms (IsPublished = true) or hide
            // the parent property (Status = 'Hidden') and re-publish those rooms so operational status
            // is preserved without exposing them publicly.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    unrepresentable_count integer;
                BEGIN
                    SELECT count(*) INTO unrepresentable_count
                    FROM "Rooms"
                    WHERE NOT "IsPublished" AND "Status" <> 'Available';

                    IF unrepresentable_count > 0 THEN
                        RAISE EXCEPTION 'Cannot roll back SeparateRoomPublicationFlag: % room row(s) are hidden with non-Available operational status (Reserved/Occupied/Maintenance). Re-publish those rooms (or hide the parent property first) before running Down.', unrepresentable_count;
                    END IF;
                END;
                $$;

                UPDATE "Rooms"
                SET "Status" = 'Hidden'
                WHERE NOT "IsPublished" AND "Status" = 'Available';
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
