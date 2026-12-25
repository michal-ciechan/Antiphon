using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewTriggerOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TriggerPolicyReason",
                table: "ReviewRuns",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "review_trigger_override",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    repository_id = table.Column<string>(type: "text", nullable: false),
                    repo = table.Column<string>(type: "text", nullable: false),
                    pr = table.Column<int>(type: "integer", nullable: true),
                    user_login = table.Column<string>(type: "text", nullable: true),
                    user_rule_revision = table.Column<int>(type: "integer", nullable: true),
                    rule_scope = table.Column<string>(type: "text", nullable: false),
                    rule_key = table.Column<string>(type: "text", nullable: false),
                    rule_source = table.Column<string>(type: "text", nullable: false),
                    rule_revision = table.Column<int>(type: "integer", nullable: true),
                    fields = table.Column<string[]>(type: "text[]", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    actor = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    removed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    removed_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_override", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "review_trigger_override_decision",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    repository_id = table.Column<string>(type: "text", nullable: false),
                    pr = table.Column<int>(type: "integer", nullable: false),
                    head_sha = table.Column<string>(type: "text", nullable: false),
                    result = table.Column<string>(type: "text", nullable: false),
                    audit_key = table.Column<string>(type: "text", nullable: false),
                    decision = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_trigger_override_decision", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_repository_id_pr_removed_at",
                table: "review_trigger_override",
                columns: new[] { "repository_id", "pr", "removed_at" });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_rule_scope_rule_key_created_at",
                table: "review_trigger_override",
                columns: new[] { "rule_scope", "rule_key", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_user_login",
                table: "review_trigger_override",
                column: "user_login");

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_decision_created_at",
                table: "review_trigger_override_decision",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_decision_repository_id_pr_created_at",
                table: "review_trigger_override_decision",
                columns: new[] { "repository_id", "pr", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_review_trigger_override_decision_repository_id_pr_head_sha_~",
                table: "review_trigger_override_decision",
                columns: new[] { "repository_id", "pr", "head_sha", "result", "audit_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "review_trigger_override");

            migrationBuilder.DropTable(
                name: "review_trigger_override_decision");

            migrationBuilder.DropColumn(
                name: "TriggerPolicyReason",
                table: "ReviewRuns");
        }
    }
}
