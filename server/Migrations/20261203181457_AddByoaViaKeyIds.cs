using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddByoaViaKeyIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DecidedViaByoaKeyId",
                table: "ReviewGates",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ViaByoaKeyId",
                table: "ReviewFindingEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Agent",
                table: "ByoaKeyRequests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecidedViaByoaKeyId",
                table: "ReviewGates");

            migrationBuilder.DropColumn(
                name: "ViaByoaKeyId",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "Agent",
                table: "ByoaKeyRequests");
        }
    }
}
