using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class AddAdminMfaAndAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FailedAttempts",
                table: "AdminMfaEnrollments",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "LastAcceptedStep",
                table: "AdminMfaEnrollments",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LockedUntil",
                table: "AdminMfaEnrollments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdminAuditEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    TargetType = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminAuditEvents", x => x.Id);
                    table.CheckConstraint("CK_AdminAuditEvents_Values", "btrim(\"Action\") <> '' AND btrim(\"TargetType\") <> '' AND btrim(\"Reason\") <> ''");
                    table.ForeignKey(
                        name: "FK_AdminAuditEvents_AuthUsers_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_AdminMfaEnrollments_Attempts",
                table: "AdminMfaEnrollments",
                sql: "\"FailedAttempts\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_ActorUserId_OccurredAt_Id",
                table: "AdminAuditEvents",
                columns: new[] { "ActorUserId", "OccurredAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_TargetType_TargetId_OccurredAt_Id",
                table: "AdminAuditEvents",
                columns: new[] { "TargetType", "TargetId", "OccurredAt", "Id" },
                descending: new[] { false, false, true, true });

            // The audit stays append-only even for a role that has wider grants than it needs.
            migrationBuilder.Sql("""
                CREATE FUNCTION "RejectAdminAuditChange"() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'AdminAuditEvents is append-only' USING ERRCODE = 'restrict_violation';
                END;
                $$;
                CREATE TRIGGER "TR_AdminAuditEvents_AppendOnly"
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "AdminAuditEvents"
                    FOR EACH STATEMENT EXECUTE FUNCTION "RejectAdminAuditChange"();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdminAuditEvents");

            migrationBuilder.Sql("""DROP FUNCTION "RejectAdminAuditChange"();""");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AdminMfaEnrollments_Attempts",
                table: "AdminMfaEnrollments");

            migrationBuilder.DropColumn(
                name: "FailedAttempts",
                table: "AdminMfaEnrollments");

            migrationBuilder.DropColumn(
                name: "LastAcceptedStep",
                table: "AdminMfaEnrollments");

            migrationBuilder.DropColumn(
                name: "LockedUntil",
                table: "AdminMfaEnrollments");
        }
    }
}
