using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleCommandKind : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CommandRequestJson",
                table: "Schedules",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommandRunJson",
                table: "ScheduleFires",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommandSha",
                table: "ScheduleFires",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SeenAt",
                table: "ScheduleFires",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SeenBy",
                table: "ScheduleFires",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CommandRequestJson",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CommandRunJson",
                table: "ScheduleFires");

            migrationBuilder.DropColumn(
                name: "CommandSha",
                table: "ScheduleFires");

            migrationBuilder.DropColumn(
                name: "SeenAt",
                table: "ScheduleFires");

            migrationBuilder.DropColumn(
                name: "SeenBy",
                table: "ScheduleFires");
        }
    }
}
