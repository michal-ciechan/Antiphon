using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleDelegateKind : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DelegateRequestJson",
                table: "Schedules",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SkipIfPreviousOpen",
                table: "Schedules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatedTaskId",
                table: "ScheduleFires",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DelegateRequestJson",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "SkipIfPreviousOpen",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatedTaskId",
                table: "ScheduleFires");
        }
    }
}
