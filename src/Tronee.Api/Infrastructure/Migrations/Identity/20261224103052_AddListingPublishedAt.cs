using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Identity
{
    /// <inheritdoc />
    public partial class AddListingPublishedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PublishedAt",
                table: "Rooms",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PublishedAt",
                table: "RentalProperties",
                type: "timestamp with time zone",
                nullable: true);

            // The time of earlier publications was not stored. The last update is the closest known value.
            migrationBuilder.Sql("""
                UPDATE "RentalProperties" SET "PublishedAt" = "UpdatedAt" WHERE "Status" = 'Published';
                UPDATE "Rooms" SET "PublishedAt" = "UpdatedAt" WHERE "IsPublished";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PublishedAt",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "PublishedAt",
                table: "RentalProperties");
        }
    }
}
