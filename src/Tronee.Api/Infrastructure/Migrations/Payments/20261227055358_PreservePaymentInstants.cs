using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Payments
{
    /// <inheritdoc />
    public partial class PreservePaymentInstants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "CreatedAtTickRemainder",
                table: "PaymentRequests",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "ObservedAtTickRemainder",
                table: "BankTransactions",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "OccurredAtTickRemainder",
                table: "BankTransactions",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentRequests_CreatedAtTickRemainder",
                table: "PaymentRequests",
                sql: "\"CreatedAtTickRemainder\" IS NULL OR (\"CreatedAtTickRemainder\" BETWEEN 0 AND 9 AND isfinite(\"CreatedAt\"))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BankTransactions_ObservedAtTickRemainder",
                table: "BankTransactions",
                sql: "\"ObservedAtTickRemainder\" IS NULL OR (\"ObservedAtTickRemainder\" BETWEEN 0 AND 9 AND isfinite(\"ObservedAt\"))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BankTransactions_OccurredAtTickRemainder",
                table: "BankTransactions",
                sql: "\"OccurredAtTickRemainder\" IS NULL OR (\"OccurredAtTickRemainder\" BETWEEN 0 AND 9 AND isfinite(\"OccurredAt\"))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "PaymentRequests", "BankTransactions" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF EXISTS (SELECT FROM "PaymentRequests" WHERE "CreatedAtTickRemainder" IS NOT NULL)
                        OR EXISTS (SELECT FROM "BankTransactions"
                                   WHERE "OccurredAtTickRemainder" IS NOT NULL OR "ObservedAtTickRemainder" IS NOT NULL)
                    THEN
                        RAISE EXCEPTION 'Cannot downgrade while payment tick remainders exist.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentRequests_CreatedAtTickRemainder",
                table: "PaymentRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_BankTransactions_ObservedAtTickRemainder",
                table: "BankTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_BankTransactions_OccurredAtTickRemainder",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "CreatedAtTickRemainder",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "ObservedAtTickRemainder",
                table: "BankTransactions");

            migrationBuilder.DropColumn(
                name: "OccurredAtTickRemainder",
                table: "BankTransactions");
        }
    }
}
