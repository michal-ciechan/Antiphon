using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class TeamHomeScenarioBook : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BaseObvious",
                table: "ScreenShots",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BaseSimple",
                table: "ScreenShots",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Obvious",
                table: "ScreenShots",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScenarioJson",
                table: "ScreenShots",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScoreWhy",
                table: "ScreenShots",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScoredBy",
                table: "ScreenShots",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Simple",
                table: "ScreenShots",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ScenarioScoreOverrides",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    StoryId = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Viewport = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Simple = table.Column<int>(type: "integer", nullable: true),
                    Obvious = table.Column<int>(type: "integer", nullable: true),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    By = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScenarioScoreOverrides", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ScenarioScoreOverrides_Host_Repo_StoryId_Viewport",
                table: "ScenarioScoreOverrides",
                columns: new[] { "Host", "Repo", "StoryId", "Viewport" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ScenarioScoreOverrides");

            migrationBuilder.DropColumn(
                name: "BaseObvious",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "BaseSimple",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "Obvious",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "ScenarioJson",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "ScoreWhy",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "ScoredBy",
                table: "ScreenShots");

            migrationBuilder.DropColumn(
                name: "Simple",
                table: "ScreenShots");
        }
    }
}
