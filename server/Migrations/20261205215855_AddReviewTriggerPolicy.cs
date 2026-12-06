using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewTriggerPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "review_repository",
                columns: table => new
                {
                    repository_id = table.Column<string>(type: "text", nullable: false),
                    host = table.Column<string>(type: "text", nullable: false),
                    full_name = table.Column<string>(type: "text", nullable: false),
                    owner = table.Column<string>(type: "text", nullable: false),
                    enrolled = table.Column<bool>(type: "boolean", nullable: false),
                    enrolled_by = table.Column<string>(type: "text", nullable: true),
                    enrolled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    layer_team = table.Column<string>(type: "text", nullable: true),
                    last_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    pr_events_7d = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_repository", x => x.repository_id);
                });

            migrationBuilder.CreateTable(
                name: "review_trigger_decision",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    host = table.Column<string>(type: "text", nullable: false),
                    repository_id = table.Column<string>(type: "text", nullable: false),
                    repo = table.Column<string>(type: "text", nullable: false),
                    pr = table.Column<int>(type: "integer", nullable: false),
                    head_sha = table.Column<string>(type: "text", nullable: false),
                    @event = table.Column<string>(name: "event", type: "text", nullable: false),
                    result = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    deciding_scope = table.Column<string>(type: "text", nullable: true),
                    deciding_key = table.Column<string>(type: "text", nullable: true),
                    deciding_source = table.Column<string>(type: "text", nullable: true),
                    deciding_revision = table.Column<int>(type: "integer", nullable: true),
                    details = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_decision", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "review_trigger_rule",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope_kind = table.Column<string>(type: "text", nullable: false),
                    scope_key = table.Column<string>(type: "text", nullable: false),
                    settings = table.Column<string>(type: "jsonb", nullable: false),
                    locked_fields = table.Column<string>(type: "jsonb", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    deleted = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_rule", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "review_trigger_rule_revision",
                columns: table => new
                {
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    settings = table.Column<string>(type: "jsonb", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    deleted = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_rule_revision", x => new { x.rule_id, x.revision });
                    table.ForeignKey(
                        name: "FK_review_trigger_rule_revision_review_trigger_rule_rule_id",
                        column: x => x.rule_id,
                        principalTable: "review_trigger_rule",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_decision_created_at",
                table: "review_trigger_decision",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_decision_repository_id_pr_created_at",
                table: "review_trigger_decision",
                columns: new[] { "repository_id", "pr", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_decision_repository_id_pr_head_sha_result",
                table: "review_trigger_decision",
                columns: new[] { "repository_id", "pr", "head_sha", "result" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_rule_scope_kind_scope_key",
                table: "review_trigger_rule",
                columns: new[] { "scope_kind", "scope_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "review_repository");

            migrationBuilder.DropTable(
                name: "review_trigger_decision");

            migrationBuilder.DropTable(
                name: "review_trigger_rule_revision");

            migrationBuilder.DropTable(
                name: "review_trigger_rule");
        }
    }
}
