using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewFindingEventSyncFailure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SyncAttemptedAt",
                table: "ReviewFindingEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SyncAttempts",
                table: "ReviewFindingEvents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SyncError",
                table: "ReviewFindingEvents",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncErrorKind",
                table: "ReviewFindingEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncFailedOperation",
                table: "ReviewFindingEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SyncNextAttemptAt",
                table: "ReviewFindingEvents",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SyncAttemptedAt",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "SyncAttempts",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "SyncError",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "SyncErrorKind",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "SyncFailedOperation",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "SyncNextAttemptAt",
                table: "ReviewFindingEvents");
        }
    }
}
