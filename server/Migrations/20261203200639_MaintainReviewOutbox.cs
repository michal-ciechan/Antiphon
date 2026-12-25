using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class MaintainReviewOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ReviewOutboxEvents_Pending",
                table: "ReviewOutboxEvents");

            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "ReviewOutboxEvents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeadLetteredAt",
                table: "ReviewOutboxEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "ReviewOutboxEvents",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextAttemptAt",
                table: "ReviewOutboxEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PartitionKey",
                table: "ReviewOutboxEvents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PrNumber",
                table: "ReviewOutboxEvents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Repo",
                table: "ReviewOutboxEvents",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReviewConfigObservations",
                columns: table => new
                {
                    PartitionKey = table.Column<string>(type: "text", nullable: false),
                    Type = table.Column<string>(type: "text", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewConfigObservations", x => new { x.PartitionKey, x.Type });
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOutboxEvents_DeadLetters",
                table: "ReviewOutboxEvents",
                column: "Sequence",
                filter: "\"DeadLetteredAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOutboxEvents_Pending",
                table: "ReviewOutboxEvents",
                column: "Sequence",
                filter: "\"PublishedAt\" IS NULL AND \"DeadLetteredAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOutboxEvents_PublishedAt",
                table: "ReviewOutboxEvents",
                column: "PublishedAt",
                filter: "\"PublishedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewConfigObservations");

            migrationBuilder.DropIndex(
                name: "IX_ReviewOutboxEvents_DeadLetters",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropIndex(
                name: "IX_ReviewOutboxEvents_Pending",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropIndex(
                name: "IX_ReviewOutboxEvents_PublishedAt",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "DeadLetteredAt",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "PartitionKey",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "PrNumber",
                table: "ReviewOutboxEvents");

            migrationBuilder.DropColumn(
                name: "Repo",
                table: "ReviewOutboxEvents");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOutboxEvents_Pending",
                table: "ReviewOutboxEvents",
                column: "Sequence",
                filter: "\"PublishedAt\" IS NULL");
        }
    }
}
