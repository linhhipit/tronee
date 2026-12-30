using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tronee.Api.Infrastructure.Migrations.Contracts
{
    /// <inheritdoc />
    public partial class AddOccupancyInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ContractOccupancyInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RentalContractId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    MoveInDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContractOccupancyInvitations", x => x.Id);
                    table.CheckConstraint("CK_ContractOccupancyInvitations_Valid", "\"IssuerId\" <> \"UserId\" AND isfinite(\"MoveInDate\") AND isfinite(\"CreatedAt\")");
                    table.ForeignKey(
                        name: "FK_StayInvites_Contract",
                        column: x => x.RentalContractId,
                        principalTable: "RentalContracts",
                        principalColumn: "RentalRequestId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StayInvites_Issuer",
                        column: x => x.IssuerId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StayInvites_User",
                        column: x => x.UserId,
                        principalTable: "AuthUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StayInvites_Contract_User_Date",
                table: "ContractOccupancyInvitations",
                columns: new[] { "RentalContractId", "UserId", "MoveInDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayInvites_Issuer",
                table: "ContractOccupancyInvitations",
                column: "IssuerId");

            migrationBuilder.CreateIndex(
                name: "IX_StayInvites_User",
                table: "ContractOccupancyInvitations",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "ContractOccupancyInvitations" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF current_setting('transaction_isolation') IN ('repeatable read', 'serializable') THEN
                        RAISE EXCEPTION 'Downgrade requires a fresh snapshot under READ COMMITTED.';
                    END IF;
                    IF EXISTS (SELECT FROM "ContractOccupancyInvitations") THEN
                        RAISE EXCEPTION 'Cannot downgrade while occupancy invitations exist.';
                    END IF;
                END
                $guard$;
                """);

            migrationBuilder.DropTable(
                name: "ContractOccupancyInvitations");
        }
    }
}
