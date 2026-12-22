using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class CreateListingMedia : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ListingMedia",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalPropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    RoomId = table.Column<Guid>(type: "uuid", nullable: true),
                    ObjectKey = table.Column<string>(type: "text", nullable: false),
                    MediaType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    IsCover = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingMedia", x => x.Id);
                    table.CheckConstraint("CK_ListingMedia_CoverImage", "NOT \"IsCover\" OR \"MediaType\" = 'Image'");
                    table.CheckConstraint("CK_ListingMedia_MediaType", "\"MediaType\" IN ('Image', 'Panorama360', 'Video')");
                    table.CheckConstraint("CK_ListingMedia_ObjectKey", "btrim(\"ObjectKey\") <> ''");
                    table.CheckConstraint("CK_ListingMedia_Owner", "(\"RentalPropertyId\" IS NOT NULL) <> (\"RoomId\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_ListingMedia_RentalProperties_RentalPropertyId",
                        column: x => x.RentalPropertyId,
                        principalTable: "RentalProperties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ListingMedia_Rooms_RoomId",
                        column: x => x.RoomId,
                        principalTable: "Rooms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ListingMedia_ObjectKey",
                table: "ListingMedia",
                column: "ObjectKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ListingMedia_PropertyCover",
                table: "ListingMedia",
                column: "RentalPropertyId",
                unique: true,
                filter: "\"RentalPropertyId\" IS NOT NULL AND \"IsCover\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_ListingMedia_RentalPropertyId",
                table: "ListingMedia",
                column: "RentalPropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_ListingMedia_RoomCover",
                table: "ListingMedia",
                column: "RoomId",
                unique: true,
                filter: "\"RoomId\" IS NOT NULL AND \"IsCover\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_ListingMedia_RoomId",
                table: "ListingMedia",
                column: "RoomId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ListingMedia");
        }
    }
}
