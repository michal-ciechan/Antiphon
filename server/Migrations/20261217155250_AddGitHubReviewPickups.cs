using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddGitHubReviewPickups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReviewPickupEnabledAtUtc",
                table: "Boards",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "GitHubReviewPickups",
                columns: table => new
                {
                    Repository = table.Column<string>(type: "text", nullable: false),
                    IssueNumber = table.Column<int>(type: "integer", nullable: false),
                    EventId = table.Column<long>(type: "bigint", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnabledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EventAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActorId = table.Column<long>(type: "bigint", nullable: false),
                    Disposition = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    AdmittedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CommentId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GitHubReviewPickups", x => new { x.Repository, x.IssueNumber, x.EventId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_GitHubReviewPickups_AdmittedAtUtc",
                table: "GitHubReviewPickups",
                column: "AdmittedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_GitHubReviewPickups_TaskId",
                table: "GitHubReviewPickups",
                column: "TaskId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GitHubReviewPickups");

            migrationBuilder.DropColumn(
                name: "ReviewPickupEnabledAtUtc",
                table: "Boards");
        }
    }
}
