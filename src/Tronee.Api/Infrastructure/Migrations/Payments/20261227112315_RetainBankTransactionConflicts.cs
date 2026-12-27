using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Payments
{
    /// <inheritdoc />
    public partial class RetainBankTransactionConflicts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BankTransactionConflicts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BankTransactionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReferenceCode = table.Column<string>(type: "text", nullable: true),
                    ReportedInvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportedRevision = table.Column<int>(type: "integer", nullable: true),
                    ReportedDepositId = table.Column<Guid>(type: "uuid", nullable: true),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    Currency = table.Column<string>(type: "text", nullable: false),
                    Direction = table.Column<string>(type: "text", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    OccurredAtTickRemainder = table.Column<short>(type: "smallint", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ObservedAtTickRemainder = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BankTransactionConflicts", x => x.Id);
                    table.CheckConstraint("CK_BankTransactionConflicts_Instants", "isfinite(\"OccurredAt\") AND \"OccurredAtTickRemainder\" BETWEEN 0 AND 9\nAND isfinite(\"ObservedAt\") AND \"ObservedAtTickRemainder\" BETWEEN 0 AND 9");
                    table.CheckConstraint("CK_BankTransactionConflicts_Values", "btrim(\"Currency\") <> '' AND \"Amount\" > 0 AND \"Amount\" < 'Infinity'::numeric\nAND \"Direction\" IN ('Incoming','Outgoing')");
                    table.ForeignKey(
                        name: "FK_BankTransactionConflicts_BankTransactions_BankTransactionId",
                        column: x => x.BankTransactionId,
                        principalTable: "BankTransactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BankTransactionConflicts_PaymentRequests_PaymentRequestId",
                        column: x => x.PaymentRequestId,
                        principalTable: "PaymentRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactionConflicts_BankTransactionId",
                table: "BankTransactionConflicts",
                column: "BankTransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactionConflicts_PaymentRequestId",
                table: "BankTransactionConflicts",
                column: "PaymentRequestId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactionConflicts_ReportedDepositId",
                table: "BankTransactionConflicts",
                column: "ReportedDepositId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactionConflicts_ReportedInvoiceId",
                table: "BankTransactionConflicts",
                column: "ReportedInvoiceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "BankTransactionConflicts" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF current_setting('transaction_isolation') IN ('repeatable read', 'serializable') THEN
                        RAISE EXCEPTION 'Downgrade requires a fresh snapshot under READ COMMITTED.';
                    END IF;
                    IF EXISTS (SELECT FROM "BankTransactionConflicts") THEN
                        RAISE EXCEPTION 'Cannot downgrade while bank transaction conflict evidence exists.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropTable(
                name: "BankTransactionConflicts");
        }
    }
}
