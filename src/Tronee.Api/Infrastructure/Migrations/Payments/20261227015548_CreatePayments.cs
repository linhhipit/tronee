using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Payments
{
    /// <inheritdoc />
    public partial class CreatePayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BankAccounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    BankBin = table.Column<string>(type: "text", nullable: false),
                    AccountNumberEncrypted = table.Column<byte[]>(type: "bytea", nullable: false),
                    AccountHolderName = table.Column<string>(type: "text", nullable: false),
                    VerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DisabledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BankAccounts", x => x.Id);
                    table.CheckConstraint("CK_BankAccounts_Details", "btrim(\"BankBin\") <> '' AND btrim(\"AccountHolderName\") <> '' AND octet_length(\"AccountNumberEncrypted\") > 0");
                    table.ForeignKey(
                        name: "FK_BankAccounts_AuthUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BankAccountConnections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BankAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "text", nullable: false),
                    ExternalConnectionId = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BankAccountConnections", x => x.Id);
                    table.CheckConstraint("CK_BankAccountConnections_Details", "btrim(\"Provider\") <> '' AND btrim(\"ExternalConnectionId\") <> '' AND btrim(\"Status\") <> ''");
                    table.ForeignKey(
                        name: "FK_BankAccountConnections_BankAccounts_BankAccountId",
                        column: x => x.BankAccountId,
                        principalTable: "BankAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PaymentRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: true),
                    RentalDepositId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReferenceCode = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentRequests", x => x.Id);
                    table.UniqueConstraint("AK_PaymentRequests_Id_ConnectionId", x => new { x.Id, x.ConnectionId });
                    table.CheckConstraint("CK_PaymentRequests_Scope", "(\"InvoiceId\" IS NOT NULL AND \"Revision\" IS NOT NULL AND \"RentalDepositId\" IS NULL)\nOR (\"InvoiceId\" IS NULL AND \"Revision\" IS NULL AND \"RentalDepositId\" IS NOT NULL)");
                    table.CheckConstraint("CK_PaymentRequests_Values", "\"Amount\" > 0 AND \"Amount\" < 'Infinity'::numeric AND btrim(\"ReferenceCode\") <> ''");
                    table.ForeignKey(
                        name: "FK_PaymentRequests_BankAccountConnections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "BankAccountConnections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentRequests_InvoiceRevisions_InvoiceId_Revision",
                        columns: x => new { x.InvoiceId, x.Revision },
                        principalTable: "InvoiceRevisions",
                        principalColumns: new[] { "InvoiceId", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentRequests_RentalDeposits_RentalDepositId",
                        column: x => x.RentalDepositId,
                        principalTable: "RentalDeposits",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BankTransactions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalTransactionId = table.Column<string>(type: "text", nullable: false),
                    Direction = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    Currency = table.Column<string>(type: "text", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PaymentRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReferenceCode = table.Column<string>(type: "text", nullable: true),
                    ReportedInvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportedRevision = table.Column<int>(type: "integer", nullable: true),
                    ReportedDepositId = table.Column<Guid>(type: "uuid", nullable: true),
                    Review = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BankTransactions", x => x.Id);
                    table.CheckConstraint("CK_BankTransactions_Review", "(\"PaymentRequestId\" IS NULL AND \"Review\" = 'Unmatched')\nOR (\"PaymentRequestId\" IS NOT NULL AND \"Review\" IN ('Candidate','Mismatch','Additional','Unavailable'))");
                    table.CheckConstraint("CK_BankTransactions_Values", "btrim(\"ExternalTransactionId\") <> '' AND btrim(\"Currency\") <> ''\nAND \"Amount\" > 0 AND \"Amount\" < 'Infinity'::numeric AND \"Direction\" IN ('Incoming','Outgoing')");
                    table.ForeignKey(
                        name: "FK_BankTransactions_BankAccountConnections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "BankAccountConnections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BankTransactions_PaymentRequests_PaymentRequestId_Connectio~",
                        columns: x => new { x.PaymentRequestId, x.ConnectionId },
                        principalTable: "PaymentRequests",
                        principalColumns: new[] { "Id", "ConnectionId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BankAccountConnections_BankAccountId",
                table: "BankAccountConnections",
                column: "BankAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_BankAccountConnections_Provider_ExternalConnectionId",
                table: "BankAccountConnections",
                columns: new[] { "Provider", "ExternalConnectionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BankAccounts_OwnerUserId",
                table: "BankAccounts",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_ConnectionId_ExternalTransactionId",
                table: "BankTransactions",
                columns: new[] { "ConnectionId", "ExternalTransactionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_ConnectionId_ReferenceCode",
                table: "BankTransactions",
                columns: new[] { "ConnectionId", "ReferenceCode" });

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_PaymentRequestId_ConnectionId",
                table: "BankTransactions",
                columns: new[] { "PaymentRequestId", "ConnectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_ReportedDepositId",
                table: "BankTransactions",
                column: "ReportedDepositId");

            migrationBuilder.CreateIndex(
                name: "IX_BankTransactions_ReportedInvoiceId",
                table: "BankTransactions",
                column: "ReportedInvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_ConnectionId_ReferenceCode",
                table: "PaymentRequests",
                columns: new[] { "ConnectionId", "ReferenceCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_InvoiceId",
                table: "PaymentRequests",
                column: "InvoiceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_InvoiceId_Revision",
                table: "PaymentRequests",
                columns: new[] { "InvoiceId", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_RentalDepositId",
                table: "PaymentRequests",
                column: "RentalDepositId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BankTransactions");

            migrationBuilder.DropTable(
                name: "PaymentRequests");

            migrationBuilder.DropTable(
                name: "BankAccountConnections");

            migrationBuilder.DropTable(
                name: "BankAccounts");
        }
    }
}
