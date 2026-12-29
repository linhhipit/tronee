using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class RecordPhysicalReturn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReturnEvidenceReference",
                table: "RentalContracts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReturnedAt",
                table: "RentalContracts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_RentalContracts_PhysicalReturn",
                table: "RentalContracts",
                sql: "(\"ReturnedAt\" IS NULL AND \"ReturnEvidenceReference\" IS NULL)\nOR (\"ReturnedAt\" IS NOT NULL AND \"ReturnEvidenceReference\" IS NOT NULL\n    AND char_length(\"ReturnEvidenceReference\") BETWEEN 1 AND 128\n    AND btrim(\"ReturnEvidenceReference\",\n        U&'\\0009\\000A\\000B\\000C\\000D\\0020\\0085\\00A0\\1680\\2000\\2001\\2002\\2003\\2004\\2005\\2006\\2007\\2008\\2009\\200A\\2028\\2029\\202F\\205F\\3000') <> ''\n    AND \"Status\" IN ('AwaitingHandover', 'AwaitingSettlement', 'Completed')\n    AND isfinite(\"ReturnedAt\")\n    AND (\"ReturnedAt\" AT TIME ZONE INTERVAL '+07:00')::date >= \"EndDate\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "RentalContracts" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF current_setting('transaction_isolation') IN ('repeatable read', 'serializable') THEN
                        RAISE EXCEPTION 'Downgrade requires a fresh snapshot under READ COMMITTED.';
                    END IF;
                    IF EXISTS (SELECT FROM "RentalContracts" WHERE "ReturnedAt" IS NOT NULL OR "ReturnEvidenceReference" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot downgrade while physical return evidence exists.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_RentalContracts_PhysicalReturn",
                table: "RentalContracts");

            migrationBuilder.DropColumn(
                name: "ReturnEvidenceReference",
                table: "RentalContracts");

            migrationBuilder.DropColumn(
                name: "ReturnedAt",
                table: "RentalContracts");
        }
    }
}
