using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddAskGrillDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NextDueAt",
                table: "Asks",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemindedAt",
                table: "Asks",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FindingDelivery",
                table: "AskPreferences",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FindingMaxPerRound",
                table: "AskPreferences",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FindingMinSeverity",
                table: "AskPreferences",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DigestOnly",
                table: "AskDeliveries",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Asks_State_NextDueAt",
                table: "Asks",
                columns: new[] { "State", "NextDueAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Asks_State_NextDueAt",
                table: "Asks");

            migrationBuilder.DropColumn(
                name: "NextDueAt",
                table: "Asks");

            migrationBuilder.DropColumn(
                name: "RemindedAt",
                table: "Asks");

            migrationBuilder.DropColumn(
                name: "FindingDelivery",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "FindingMaxPerRound",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "FindingMinSeverity",
                table: "AskPreferences");

            migrationBuilder.DropColumn(
                name: "DigestOnly",
                table: "AskDeliveries");
        }
    }
}
