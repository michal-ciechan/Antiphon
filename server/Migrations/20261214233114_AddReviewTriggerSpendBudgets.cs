using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewTriggerSpendBudgets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "rounds",
                table: "review_trigger_budget",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "review_run_budget_scope",
                columns: table => new
                {
                    run_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_review_run_budget_scope", x => new { x.run_id, x.scope, x.key });
                });

            migrationBuilder.CreateIndex(
                name: "IX_review_run_budget_scope_created_at",
                table: "review_run_budget_scope",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_review_run_budget_scope_scope_key",
                table: "review_run_budget_scope",
                columns: new[] { "scope", "key" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "review_run_budget_scope");

            migrationBuilder.DropColumn(
                name: "rounds",
                table: "review_trigger_budget");
        }
    }
}
