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

            // Controlled rollback guard (D57-159, Q04):
            // Before backfilling or dropping IsPublished, project the post-backfill Status for EVERY row in "Rooms"
            // (including soft-deleted rows, because legacy CK_Rooms_Values applies to all rows) and reject Down with
            // per-category counts if any row cannot be safely represented under the legacy schema:
            //   1. published_parent_hidden: live hidden room with Status <> 'Available' under a live Published parent
            //      property (legacy schema has no IsPublished flag, so it would become publicly visible).
            //   2. fixed_null_rent: Fixed room (live or soft-deleted) with MonthlyRent IS NULL whose post-backfill
            //      Status <> 'Hidden' (rejected by legacy CK_Rooms_Values).
            //   3. invalid_status: row whose post-backfill Status is outside the legacy allowed set.
            //   4. other_legacy_check: any other row violating legacy CK_Rooms_Values.
            // Recovery paths before running Down:
            //   - Hidden rooms under a Published parent: hide the parent property via API
            //     (POST /api/properties/{id}/publication with published=false -> Status='Hidden').
            //   - Fixed rooms missing MonthlyRent: set a valid rent via POST /api/properties/{id}/rooms/{roomId}/pricing
            //     (allowed at any Status and keeps IsPublished unchanged so listings stay hidden), or backfill
            //     soft-deleted rows before running Down.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    published_parent_hidden_count integer;
                    fixed_null_rent_count integer;
                    invalid_status_count integer;
                    other_check_violation_count integer;
                BEGIN
                    SELECT count(*) INTO published_parent_hidden_count
                    FROM "Rooms" AS r
                    INNER JOIN "RentalProperties" AS p ON p."Id" = r."RentalPropertyId"
                    WHERE r."DeletedAt" IS NULL
                      AND NOT r."IsPublished"
                      AND r."Status" <> 'Available'
                      AND p."DeletedAt" IS NULL
                      AND p."Status" = 'Published';

                    WITH projected AS (
                        SELECT
                            r."RoomNumber",
                            r."AreaM2",
                            r."MaxOccupants",
                            r."PricingMode",
                            r."MonthlyRent",
                            CASE
                                WHEN NOT r."IsPublished" AND r."Status" = 'Available' THEN 'Hidden'
                                ELSE r."Status"
                            END AS next_status
                        FROM "Rooms" AS r
                    )
                    SELECT
                        count(*) FILTER (
                            WHERE p."PricingMode" = 'Fixed'
                              AND p."MonthlyRent" IS NULL
                              AND p.next_status <> 'Hidden'
                        ),
                        count(*) FILTER (
                            WHERE p.next_status IS NULL
                               OR p.next_status NOT IN ('Hidden', 'Available', 'Reserved', 'Occupied', 'Maintenance')
                        ),
                        count(*) FILTER (
                            WHERE NOT (p."PricingMode" = 'Fixed' AND p."MonthlyRent" IS NULL AND p.next_status <> 'Hidden')
                              AND p.next_status IN ('Hidden', 'Available', 'Reserved', 'Occupied', 'Maintenance')
                              AND (
                                  btrim(p."RoomNumber") <> ''
                                  AND p."AreaM2" > 0
                                  AND p."MaxOccupants" > 0
                                  AND (
                                      (p."PricingMode" = 'ByOccupancy' AND p."MonthlyRent" IS NULL)
                                      OR (p."PricingMode" = 'Fixed'
                                          AND ((p."MonthlyRent" IS NULL AND p.next_status = 'Hidden') OR p."MonthlyRent" > 0)
                                          AND (p.next_status = 'Hidden' OR p."MonthlyRent" IS NOT NULL))
                                  )
                              ) IS NOT TRUE
                        )
                    INTO fixed_null_rent_count, invalid_status_count, other_check_violation_count
                    FROM projected AS p;

                    IF published_parent_hidden_count > 0
                       OR fixed_null_rent_count > 0
                       OR invalid_status_count > 0
                       OR other_check_violation_count > 0 THEN
                        RAISE EXCEPTION 'Cannot roll back SeparateRoomPublicationFlag: published_parent_hidden=%, fixed_null_rent=%, invalid_status=%, other_legacy_check=% room row(s). Hide published parent properties via API and set valid MonthlyRent via POST /rooms/{roomId}/pricing (or backfill soft-deleted rows) before running Down.',
                            published_parent_hidden_count, fixed_null_rent_count, invalid_status_count, other_check_violation_count;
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
