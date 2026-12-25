using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Billing
{
    /// <inheritdoc />
    public partial class CreateInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Invoices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceNumber = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    BillToUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    BillingMonth = table.Column<DateOnly>(type: "date", nullable: false),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EditingStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PaidAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancellationReason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invoices", x => x.Id);
                    table.CheckConstraint("CK_Invoices_PaymentsClosed", " \"Status\" <> 'Paid' ");
                    table.CheckConstraint("CK_Invoices_Status", "\"Status\" IN ('Unpaid', 'Paid', 'NoPaymentRequired', 'Cancelled')\nAND (\"Status\" = 'NoPaymentRequired') = (\"DueDate\" IS NULL)\nAND (\"Status\" = 'Paid') = (\"PaidAt\" IS NOT NULL)\nAND (\"Status\" = 'Cancelled') = (\"CancelledAt\" IS NOT NULL)\nAND (\"Status\" = 'Cancelled') = (\"CancellationReason\" IS NOT NULL)\nAND (\"CancellationReason\" IS NULL OR btrim(\"CancellationReason\") <> '')\nAND (\"EditingStartedAt\" IS NULL OR \"Status\" = 'Unpaid')");
                    table.CheckConstraint("CK_Invoices_Values", "btrim(\"InvoiceNumber\") <> '' AND EXTRACT(DAY FROM \"BillingMonth\") = 1 AND \"Revision\" >= 1\nAND \"IssuedAt\" >= \"CreatedAt\"");
                    table.ForeignKey(
                        name: "FK_Invoices_AuthUsers_BillToUserId",
                        column: x => x.BillToUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Invoices_RentalContracts_RentalContractId",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "InvoiceRevisions",
                columns: table => new
                {
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceRevisions", x => new { x.InvoiceId, x.Revision });
                    table.CheckConstraint("CK_InvoiceRevisions_Revision", " \"Revision\" >= 1 ");
                    table.ForeignKey(
                        name: "FK_InvoiceRevisions_AuthUsers_IssuedByUserId",
                        column: x => x.IssuedByUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_InvoiceRevisions_Invoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalTable: "Invoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "InvoiceItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ItemType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ServiceTypeId = table.Column<Guid>(type: "uuid", nullable: true),
                    DescriptionSnapshot = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    Details = table.Column<string>(type: "jsonb", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(14,2)", precision: 14, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvoiceItems", x => x.Id);
                    table.CheckConstraint("CK_InvoiceItems_Details", "(\"Details\" ->> 'quantity') IS NOT NULL AND (\"Details\" ->> 'unit') IS NOT NULL\nAND (\"Details\" ->> 'unitPrice') IS NOT NULL AND (\"Details\" -> 'inputs') IS NOT NULL");
                    table.CheckConstraint("CK_InvoiceItems_Values", "\"ItemType\" IN ('Rent', 'Service', 'Surcharge', 'Deduction')\nAND (\"ItemType\" = 'Service') = (\"ServiceTypeId\" IS NOT NULL)\nAND btrim(\"DescriptionSnapshot\") <> '' AND \"PeriodStart\" < \"PeriodEnd\"\nAND CASE WHEN \"ItemType\" = 'Deduction' THEN \"Amount\" <= 0 ELSE \"Amount\" >= 0 END");
                    table.ForeignKey(
                        name: "FK_InvoiceItems_BillingServiceTypes_ServiceTypeId",
                        column: x => x.ServiceTypeId,
                        principalTable: "BillingServiceTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_InvoiceItems_InvoiceRevisions_InvoiceId_Revision",
                        columns: x => new { x.InvoiceId, x.Revision },
                        principalTable: "InvoiceRevisions",
                        principalColumns: new[] { "InvoiceId", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceItems_InvoiceId_Revision",
                table: "InvoiceItems",
                columns: new[] { "InvoiceId", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceItems_ServiceTypeId",
                table: "InvoiceItems",
                column: "ServiceTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceRevisions_IssuedByUserId",
                table: "InvoiceRevisions",
                column: "IssuedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_BillToUserId_BillingMonth",
                table: "Invoices",
                columns: new[] { "BillToUserId", "BillingMonth" });

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_InvoiceNumber",
                table: "Invoices",
                column: "InvoiceNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_OneInForcePerMonth",
                table: "Invoices",
                columns: new[] { "RentalContractId", "BillToUserId", "BillingMonth" },
                unique: true,
                filter: "\"Status\" <> 'Cancelled'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InvoiceItems");

            migrationBuilder.DropTable(
                name: "InvoiceRevisions");

            migrationBuilder.DropTable(
                name: "Invoices");
        }
    }
}
