using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddAskQuietHours : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DigestMinutes",
                table: "AskPreferences",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "HeldSince",
                table: "AskPreferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastDigestAt",
                table: "AskPreferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QuietHours",
                table: "AskPreferences",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TimeZone",
                table: "AskPreferences",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DigestMinutes",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "HeldSince",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "LastDigestAt",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "QuietHours",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "TimeZone",
                table: "AskPreferences");
        }
    }
}
