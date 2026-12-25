using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Property
{
    /// <inheritdoc />
    public partial class CreateFavoriteListings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FavoriteListings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    RoomId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FavoriteListings", x => x.Id);
                    table.CheckConstraint("CK_FavoriteListings_Target", " num_nonnulls(\"RentalPropertyId\", \"RoomId\") = 1 ");
                    table.ForeignKey(
                        name: "FK_FavoriteListings_AuthUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FavoriteListings_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FavoriteListings_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FavoriteListings_RentalPropertyId",
                table: "FavoriteListings",
                column: "RentalPropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_FavoriteListings_RoomId",
                table: "FavoriteListings",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_FavoriteListings_UserId_CreatedAt_Id",
                table: "FavoriteListings",
                columns: new[] { "UserId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_FavoriteListings_UserProperty",
                table: "FavoriteListings",
                columns: new[] { "UserId", "RentalPropertyId" },
                unique: true,
                filter: "\"RentalPropertyId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FavoriteListings_UserRoom",
                table: "FavoriteListings",
                columns: new[] { "UserId", "RoomId" },
                unique: true,
                filter: "\"RoomId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FavoriteListings");
        }
    }
}
