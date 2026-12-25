using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewSourcePinEventDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Draft",
                table: "ReviewSourcePinEvents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DraftOrigin",
                table: "ReviewSourcePinEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "FlaggedOutputs",
                table: "ReviewSourcePinEvents",
                type: "text[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Draft",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "DraftOrigin",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "FlaggedOutputs",
                table: "ReviewSourcePinEvents");
        }
    }
}
