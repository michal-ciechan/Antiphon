using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewQueueFilters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "QueueFilters",
                table: "ReviewUserPreferences",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ChangedLines",
                table: "ReviewSubjects",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDraft",
                table: "ReviewSubjects",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<List<string>>(
                name: "Labels",
                table: "ReviewSubjects",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "QueueFilters",
                table: "ReviewUserPreferences");

            migrationBuilder.DropColumn(
                name: "ChangedLines",
                table: "ReviewSubjects");

            migrationBuilder.DropColumn(
                name: "IsDraft",
                table: "ReviewSubjects");

            migrationBuilder.DropColumn(
                name: "Labels",
                table: "ReviewSubjects");
        }
    }
}
