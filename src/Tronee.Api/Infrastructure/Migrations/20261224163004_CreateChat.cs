using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CreateChat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Conversations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DirectUserLowId = table.Column<Guid>(type: "uuid", nullable: true),
                    DirectUserHighId = table.Column<Guid>(type: "uuid", nullable: true),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Conversations", x => x.Id);
                    table.CheckConstraint("CK_Conversations_Type", "(\"Type\" = 'Direct' AND \"DirectUserLowId\" IS NOT NULL AND \"DirectUserHighId\" IS NOT NULL\n    AND \"DirectUserLowId\" < \"DirectUserHighId\" AND \"RentalPropertyId\" IS NULL AND \"Title\" IS NULL)\nOR (\"Type\" = 'PropertyGroup' AND \"DirectUserLowId\" IS NULL AND \"DirectUserHighId\" IS NULL\n    AND \"RentalPropertyId\" IS NOT NULL AND \"Title\" IS NOT NULL AND btrim(\"Title\") <> '')\nOR (\"Type\" = 'Support' AND \"DirectUserLowId\" IS NULL AND \"DirectUserHighId\" IS NULL\n    AND \"RentalPropertyId\" IS NULL AND \"Title\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_Conversations_AuthUsers_DirectUserHighId",
                        column: x => x.DirectUserHighId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Conversations_AuthUsers_DirectUserLowId",
                        column: x => x.DirectUserLowId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Conversations_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ChatMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SenderParticipantId = table.Column<Guid>(type: "uuid", nullable: true),
                    SenderKind = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Body = table.Column<string>(type: "text", nullable: true),
                    SharedRentalPropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    SharedRoomId = table.Column<Guid>(type: "uuid", nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatMessages", x => x.Id);
                    table.UniqueConstraint("AK_ChatMessages_ConversationId_Id", x => new { x.ConversationId, x.Id });
                    table.CheckConstraint("CK_ChatMessages_Content", "(\"Body\" IS NULL OR btrim(\"Body\") <> '') AND num_nonnulls(\"SharedRentalPropertyId\", \"SharedRoomId\") <= 1");
                    table.CheckConstraint("CK_ChatMessages_Sender", "(\"SenderKind\" = 'User' AND \"SenderParticipantId\" IS NOT NULL)\nOR (\"SenderKind\" = 'System' AND \"SenderParticipantId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_ChatMessages_Conversations_ConversationId",
                        column: x => x.ConversationId,
                        principalTable: "Conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ChatMessages_RentalProperties_SharedRentalPropertyId",
                        column: x => x.SharedRentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ChatMessages_Rooms_SharedRoomId",
                        column: x => x.SharedRoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ConversationParticipants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    JoinedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeftAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastReadMessageId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConversationParticipants", x => x.Id);
                    table.UniqueConstraint("AK_ConversationParticipants_ConversationId_Id", x => new { x.ConversationId, x.Id });
                    table.CheckConstraint("CK_ConversationParticipants_Role", " \"Role\" IN ('Admin', 'Member') ");
                    table.CheckConstraint("CK_ConversationParticipants_Times", " \"LeftAt\" IS NULL OR \"LeftAt\" >= \"JoinedAt\" ");
                    table.ForeignKey(
                        name: "FK_ConversationParticipants_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ConversationParticipants_Conversations_ConversationId",
                        column: x => x.ConversationId,
                        principalTable: "Conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ConversationParticipants_LastReadMessage",
                        columns: x => new { x.ConversationId, x.LastReadMessageId },
                        principalTable: "ChatMessages",
                        principalColumns: new[] { "ConversationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_ConversationId_SenderParticipantId",
                table: "ChatMessages",
                columns: new[] { "ConversationId", "SenderParticipantId" });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_ConversationId_SentAt_Id",
                table: "ChatMessages",
                columns: new[] { "ConversationId", "SentAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_SharedRentalPropertyId",
                table: "ChatMessages",
                column: "SharedRentalPropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_SharedRoomId",
                table: "ChatMessages",
                column: "SharedRoomId");

            migrationBuilder.CreateIndex(
                name: "IX_ConversationParticipants_Active",
                table: "ConversationParticipants",
                columns: new[] { "ConversationId", "UserId" },
                unique: true,
                filter: "\"LeftAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ConversationParticipants_ConversationId_LastReadMessageId",
                table: "ConversationParticipants",
                columns: new[] { "ConversationId", "LastReadMessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_ConversationParticipants_UserId",
                table: "ConversationParticipants",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Conversations_DirectPair",
                table: "Conversations",
                columns: new[] { "DirectUserLowId", "DirectUserHighId" },
                unique: true,
                filter: "\"Type\" = 'Direct'");

            migrationBuilder.CreateIndex(
                name: "IX_Conversations_DirectUserHighId",
                table: "Conversations",
                column: "DirectUserHighId");

            migrationBuilder.CreateIndex(
                name: "IX_Conversations_PropertyGroup",
                table: "Conversations",
                column: "RentalPropertyId",
                unique: true,
                filter: "\"Type\" = 'PropertyGroup'");

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_SenderParticipant",
                table: "ChatMessages",
                columns: new[] { "ConversationId", "SenderParticipantId" },
                principalTable: "ConversationParticipants",
                principalColumns: new[] { "ConversationId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_Conversations_ConversationId",
                table: "ChatMessages");

            migrationBuilder.DropForeignKey(
                name: "FK_ConversationParticipants_Conversations_ConversationId",
                table: "ConversationParticipants");

            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_SenderParticipant",
                table: "ChatMessages");

            migrationBuilder.DropTable(
                name: "Conversations");

            migrationBuilder.DropTable(
                name: "ConversationParticipants");

            migrationBuilder.DropTable(
                name: "ChatMessages");
        }
    }
}
