using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Communication
{
    /// <inheritdoc />
    public partial class CreateSupportCases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SupportCases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CaseNumber = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    RequesterUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Workspace = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    ContextType = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ContextId = table.Column<Guid>(type: "uuid", nullable: true),
                    DiagnosticRef = table.Column<Guid>(type: "uuid", nullable: true),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupportCases", x => x.Id);
                    table.CheckConstraint("CK_SupportCases_Status", " \"Status\" IN ('Received', 'InProgress', 'AwaitingRequester', 'Closed') ");
                    table.CheckConstraint("CK_SupportCases_Text", " btrim(\"CaseNumber\") <> '' AND btrim(\"ContextType\") <> '' ");
                    table.CheckConstraint("CK_SupportCases_Workspace", " \"Workspace\" IN ('Tenant', 'Landlord') ");
                    table.ForeignKey(
                        name: "FK_SupportCases_AuthUsers_RequesterUserId",
                        column: x => x.RequesterUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportCases_Conversations_ConversationId",
                        column: x => x.ConversationId,
                        principalTable: "Conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SupportCaseStatusHistory",
                columns: table => new
                {
                    SupportCaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ChangedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupportCaseStatusHistory", x => new { x.SupportCaseId, x.Sequence });
                    table.CheckConstraint("CK_SupportCaseStatusHistory_Sequence", " \"Sequence\" >= 1 ");
                    table.CheckConstraint("CK_SupportCaseStatusHistory_Status", " \"Status\" IN ('Received', 'InProgress', 'AwaitingRequester', 'Closed') ");
                    table.ForeignKey(
                        name: "FK_SupportCaseStatusHistory_AuthUsers_ChangedByUserId",
                        column: x => x.ChangedByUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SupportCaseStatusHistory_SupportCases_SupportCaseId",
                        column: x => x.SupportCaseId,
                        principalTable: "SupportCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupportCases_CaseNumber",
                table: "SupportCases",
                column: "CaseNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SupportCases_ConversationId",
                table: "SupportCases",
                column: "ConversationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SupportCases_RequesterUserId_CreatedAt_Id",
                table: "SupportCases",
                columns: new[] { "RequesterUserId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_SupportCases_Status_CreatedAt_Id",
                table: "SupportCases",
                columns: new[] { "Status", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportCaseStatusHistory_ChangedByUserId",
                table: "SupportCaseStatusHistory",
                column: "ChangedByUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupportCaseStatusHistory");

            migrationBuilder.DropTable(
                name: "SupportCases");
        }
    }
}
