using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewChasers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Chasers",
                table: "AskPreferences",
                type: "boolean",
                nullable: false,
                // GitHub #284: existing preferences keep the chaser on; the model sets no default, so an opt-out (false) is always written.
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "ReviewChaserStates",
                columns: table => new
                {
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Target = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    LastSlotAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastCount = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewChaserStates", x => new { x.Kind, x.Target });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewChaserStates");

            migrationBuilder.DropColumn(
                name: "Chasers",
                table: "AskPreferences");
        }
    }
}
