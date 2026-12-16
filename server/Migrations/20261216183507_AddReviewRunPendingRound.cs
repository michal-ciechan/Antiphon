using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewRunPendingRound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "pending_round_debounce_seconds",
                table: "ReviewRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "pending_round_due_at",
                table: "ReviewRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "pending_round_first_push_at",
                table: "ReviewRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pending_round_head",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "pending_round_last_push_at",
                table: "ReviewRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pending_round_last_push_by",
                table: "ReviewRuns",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "pending_round_max_due_at",
                table: "ReviewRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "pending_round_pushes",
                table: "ReviewRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_pending_round_due_at",
                table: "ReviewRuns",
                column: "pending_round_due_at",
                filter: "pending_round_due_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ReviewRuns_pending_round_due_at",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_debounce_seconds",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_due_at",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_first_push_at",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_head",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_last_push_at",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_last_push_by",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_max_due_at",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "pending_round_pushes",
                table: "ReviewRuns");
        }
    }
}
