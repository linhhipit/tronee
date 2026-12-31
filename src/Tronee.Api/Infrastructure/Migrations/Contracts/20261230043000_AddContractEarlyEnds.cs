using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class AddContractEarlyEnds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ContractEarlyEnds",
                columns: table => new
                {
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposalId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PaymentPlan = table.Column<string>(type: "text", nullable: false),
                    DepositPlan = table.Column<string>(type: "text", nullable: false),
                    AppliedCount = table.Column<int>(type: "integer", nullable: false),
                    OriginalStartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    OriginalEndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    OriginalMonthlyRent = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false),
                    OriginalPaymentDay = table.Column<int>(type: "integer", nullable: false),
                    OriginalOccupantCount = table.Column<int>(type: "integer", nullable: false),
                    OriginalRules = table.Column<string>(type: "text", nullable: true),
                    Tenant = table.Column<Guid>(type: "uuid", nullable: false),
                    Landlord = table.Column<Guid>(type: "uuid", nullable: false),
                    LandlordConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    TenantConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeclinedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DeclinedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SupersededByAppendixId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProposedAtTicks = table.Column<short>(type: "smallint", nullable: false),
                    LandlordConfirmedAtTicks = table.Column<short>(type: "smallint", nullable: true),
                    TenantConfirmedAtTicks = table.Column<short>(type: "smallint", nullable: true),
                    DeclinedAtTicks = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractEarlyEnds", x => new { x.RentalContractId, x.ProposalId });
                    table.CheckConstraint("CK_ContractEarlyEnds_Agreement", "\"LandlordConfirmedAt\" IS NULL OR \"TenantConfirmedAt\" IS NULL\nOR (\"DeclinedBy\" IS NULL AND \"SupersededByAppendixId\" IS NULL)");
                    table.CheckConstraint("CK_ContractEarlyEnds_Confirmations", "(\"LandlordConfirmedAt\" IS NULL OR (isfinite(\"LandlordConfirmedAt\")\n    AND (\"LandlordConfirmedAt\", \"LandlordConfirmedAtTicks\") >= (\"ProposedAt\", \"ProposedAtTicks\")\n    AND (\"LandlordConfirmedAt\" AT TIME ZONE INTERVAL '+07:00')::date < \"EndDate\"))\nAND (\"TenantConfirmedAt\" IS NULL OR (isfinite(\"TenantConfirmedAt\")\n    AND (\"TenantConfirmedAt\", \"TenantConfirmedAtTicks\") >= (\"ProposedAt\", \"ProposedAtTicks\")\n    AND (\"TenantConfirmedAt\" AT TIME ZONE INTERVAL '+07:00')::date < \"EndDate\"))");
                    table.CheckConstraint("CK_ContractEarlyEnds_Decline", "(\"DeclinedBy\" IS NULL AND \"DeclinedAt\" IS NULL)\nOR (\"DeclinedBy\" IS NOT NULL AND \"DeclinedAt\" IS NOT NULL AND isfinite(\"DeclinedAt\")\n    AND \"SupersededByAppendixId\" IS NULL\n    AND (\"DeclinedAt\", \"DeclinedAtTicks\") >= (\"ProposedAt\", \"ProposedAtTicks\")\n    AND (\"LandlordConfirmedAt\" IS NULL\n        OR (\"DeclinedAt\", \"DeclinedAtTicks\") >= (\"LandlordConfirmedAt\", \"LandlordConfirmedAtTicks\"))\n    AND (\"TenantConfirmedAt\" IS NULL\n        OR (\"DeclinedAt\", \"DeclinedAtTicks\") >= (\"TenantConfirmedAt\", \"TenantConfirmedAtTicks\")))");
                    table.CheckConstraint("CK_ContractEarlyEnds_Parties", "\"RentalContractId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"ProposalId\" <> '00000000-0000-0000-0000-000000000000'\nAND \"Tenant\" <> \"Landlord\" AND \"ProposedBy\" IN (\"Tenant\", \"Landlord\")\nAND (\"DeclinedBy\" IS NULL OR \"DeclinedBy\" IN (\"Tenant\", \"Landlord\"))");
                    table.CheckConstraint("CK_ContractEarlyEnds_Plans", "char_length(btrim(\"PaymentPlan\", U&'\\0009\\000A\\000B\\000C\\000D\\0020\\0085\\00A0\\1680\\2000\\2001\\2002\\2003\\2004\\2005\\2006\\2007\\2008\\2009\\200A\\2028\\2029\\202F\\205F\\3000')) BETWEEN 1 AND 1000\nAND char_length(btrim(\"DepositPlan\", U&'\\0009\\000A\\000B\\000C\\000D\\0020\\0085\\00A0\\1680\\2000\\2001\\2002\\2003\\2004\\2005\\2006\\2007\\2008\\2009\\200A\\2028\\2029\\202F\\205F\\3000')) BETWEEN 1 AND 1000");
                    table.CheckConstraint("CK_ContractEarlyEnds_Terms", "\"AppliedCount\" >= 0 AND \"OriginalPaymentDay\" BETWEEN 1 AND 28 AND \"OriginalOccupantCount\" > 0\nAND \"OriginalMonthlyRent\" > 0 AND \"OriginalMonthlyRent\" <> 'NaN'::numeric\nAND isfinite(\"OriginalStartDate\") AND isfinite(\"OriginalEndDate\") AND isfinite(\"EndDate\")\nAND isfinite(\"ProposedAt\")\nAND \"OriginalStartDate\" <= (\"ProposedAt\" AT TIME ZONE INTERVAL '+07:00')::date\nAND (\"ProposedAt\" AT TIME ZONE INTERVAL '+07:00')::date < \"EndDate\"\nAND \"EndDate\" < \"OriginalEndDate\"");
                    table.CheckConstraint("CK_ContractEarlyEnds_Ticks", "\"ProposedAtTicks\" BETWEEN 0 AND 9\nAND (\"LandlordConfirmedAt\" IS NULL) = (\"LandlordConfirmedAtTicks\" IS NULL)\nAND (\"LandlordConfirmedAtTicks\" IS NULL OR \"LandlordConfirmedAtTicks\" BETWEEN 0 AND 9)\nAND (\"TenantConfirmedAt\" IS NULL) = (\"TenantConfirmedAtTicks\" IS NULL)\nAND (\"TenantConfirmedAtTicks\" IS NULL OR \"TenantConfirmedAtTicks\" BETWEEN 0 AND 9)\nAND (\"DeclinedAt\" IS NULL) = (\"DeclinedAtTicks\" IS NULL)\nAND (\"DeclinedAtTicks\" IS NULL OR \"DeclinedAtTicks\" BETWEEN 0 AND 9)");
                    table.ForeignKey(
                        name: "FK_ContractEarlyEnds_AuthUsers_Landlord",
                        column: x => x.Landlord,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractEarlyEnds_AuthUsers_Tenant",
                        column: x => x.Tenant,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractEarlyEnds_ContractAppendices_SupersededByAppendixId",
                        column: x => x.SupersededByAppendixId,
                        principalTable: "ContractAppendices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ContractEarlyEnds_RentalContracts_RentalContractId",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContractEarlyEnds_Landlord",
                table: "ContractEarlyEnds",
                column: "Landlord");

            migrationBuilder.CreateIndex(
                name: "IX_ContractEarlyEnds_OneActive",
                table: "ContractEarlyEnds",
                column: "RentalContractId",
                unique: true,
                filter: "\"DeclinedBy\" IS NULL AND \"SupersededByAppendixId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ContractEarlyEnds_SupersededByAppendixId",
                table: "ContractEarlyEnds",
                column: "SupersededByAppendixId");

            migrationBuilder.CreateIndex(
                name: "IX_ContractEarlyEnds_Tenant",
                table: "ContractEarlyEnds",
                column: "Tenant");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "ContractEarlyEnds" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF current_setting('transaction_isolation') IN ('repeatable read', 'serializable') THEN
                        RAISE EXCEPTION 'Downgrade requires a fresh snapshot under READ COMMITTED.';
                    END IF;
                    IF EXISTS (SELECT FROM "ContractEarlyEnds") THEN
                        RAISE EXCEPTION 'Cannot downgrade while early end agreements exist.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropTable(
                name: "ContractEarlyEnds");
        }
    }
}
