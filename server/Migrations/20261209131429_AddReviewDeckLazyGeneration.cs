using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewDeckLazyGeneration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "InputTokens",
                table: "ReviewDecks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "OutputTokens",
                table: "ReviewDecks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "PromptVersion",
                table: "ReviewDecks",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<decimal>(
                name: "RegenerationCostUsd",
                table: "ReviewDecks",
                type: "numeric(18,6)",
                precision: 18,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "SlideVersionsJson",
                table: "ReviewDecks",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "ReviewUserPreferences",
                columns: table => new
                {
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DeckGeneration = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewUserPreferences", x => x.Login);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewUserPreferences");

            migrationBuilder.DropColumn(
                name: "InputTokens",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "OutputTokens",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "PromptVersion",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "RegenerationCostUsd",
                table: "ReviewDecks");

            migrationBuilder.DropColumn(
                name: "SlideVersionsJson",
                table: "ReviewDecks");
        }
    }
}
