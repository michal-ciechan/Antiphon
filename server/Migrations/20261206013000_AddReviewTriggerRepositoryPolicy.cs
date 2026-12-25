using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    public partial class AddReviewTriggerRepositoryPolicy : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>("metadata", "review_repository", "jsonb", nullable: true);
            migrationBuilder.AddColumn<string>("repo_file", "review_repository", "jsonb", nullable: true);
            migrationBuilder.CreateTable(
                name: "review_trigger_budget",
                columns: table => new
                {
                    scope = table.Column<string>(type: "text", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    runs = table.Column<int>(type: "integer", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_review_trigger_budget", row => new { row.scope, row.key, row.day }));
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable("review_trigger_budget");
            migrationBuilder.DropColumn("repo_file", "review_repository");
            migrationBuilder.DropColumn("metadata", "review_repository");
        }
    }
}
