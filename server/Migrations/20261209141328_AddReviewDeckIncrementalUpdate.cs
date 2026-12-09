using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewDeckIncrementalUpdate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PreviousDeckId",
                table: "ReviewDecks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousHeadSha",
                table: "ReviewDecks",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "StoredInParts",
                table: "ReviewDecks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "UpdateJson",
                table: "ReviewDecks",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UpdateMode",
                table: "ReviewDecks",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReviewDeckParts",
                columns: table => new
                {
                    DeckId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewDeckParts", x => new { x.DeckId, x.Name });
                    table.ForeignKey(
                        name: "FK_ReviewDeckParts_ReviewDecks_DeckId",
                        column: x => x.DeckId,
                        principalTable: "ReviewDecks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewDeckParts");

            migrationBuilder.DropColumn(
                name: "PreviousDeckId",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "PreviousHeadSha",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "StoredInParts",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "UpdateJson",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "UpdateMode",
                table: "ReviewDecks");
        }
    }
}
