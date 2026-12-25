using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Communication
{
    /// <inheritdoc />
    public partial class CreateChatMessageAttachments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChatMessageAttachments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ChatMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    ObjectKey = table.Column<string>(type: "text", nullable: false),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    MimeType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatMessageAttachments", x => x.Id);
                    table.CheckConstraint("CK_ChatMessageAttachments_FileName", " btrim(\"FileName\") <> '' ");
                    table.CheckConstraint("CK_ChatMessageAttachments_MimeType", " \"MimeType\" IN ('image/jpeg', 'image/png', 'image/webp', 'application/pdf') ");
                    table.CheckConstraint("CK_ChatMessageAttachments_SizeBytes", " \"SizeBytes\" BETWEEN 1 AND 10485760 ");
                    table.ForeignKey(
                        name: "FK_ChatMessageAttachments_ChatMessages_ChatMessageId",
                        column: x => x.ChatMessageId,
                        principalTable: "ChatMessages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessageAttachments_ChatMessageId",
                table: "ChatMessageAttachments",
                column: "ChatMessageId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessageAttachments_ObjectKey",
                table: "ChatMessageAttachments",
                column: "ObjectKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatMessageAttachments");
        }
    }
}
