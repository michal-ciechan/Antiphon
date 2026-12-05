using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewTriggerCoverageNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "review_trigger_coverage_note",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    event_type = table.Column<string>(type: "text", nullable: true),
                    action = table.Column<string>(type: "text", nullable: true),
                    repo = table.Column<string>(type: "text", nullable: true),
                    pr = table.Column<int>(type: "integer", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: false),
                    delivery_id = table.Column<string>(type: "text", nullable: true),
                    details = table.Column<JsonElement>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_coverage_note", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_coverage_note_created_at",
                table: "review_trigger_coverage_note",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_coverage_note_kind_event_type_action",
                table: "review_trigger_coverage_note",
                columns: new[] { "kind", "event_type", "action" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "review_trigger_coverage_note");
        }
    }
}
