using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class AddTransferExpiry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ContractAppendices_Status",
                table: "ContractAppendices");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContractAppendices_Status",
                table: "ContractAppendices",
                sql: "\"Status\" IN ('Draft', 'PendingSignatures', 'AwaitingDocument', 'Signed', 'Applied', 'Cancelled', 'Withdrawn',\n    'Declined', 'Conflict', 'Expired')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "ContractAppendices" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF current_setting('transaction_isolation') IN ('repeatable read', 'serializable') THEN
                        RAISE EXCEPTION 'Downgrade requires a fresh snapshot under READ COMMITTED.';
                    END IF;
                    IF EXISTS (SELECT FROM "ContractAppendices" WHERE "Status" = 'Expired') THEN
                        RAISE EXCEPTION 'Cannot downgrade while expired appendices exist.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_ContractAppendices_Status",
                table: "ContractAppendices");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ContractAppendices_Status",
                table: "ContractAppendices",
                sql: "\"Status\" IN ('Draft', 'PendingSignatures', 'AwaitingDocument', 'Signed', 'Applied', 'Cancelled', 'Withdrawn',\n    'Declined', 'Conflict')");
        }
    }
}
