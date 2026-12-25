using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewPromptChangeRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewPromptChangeRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Host = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Repo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Target = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Anchor = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PromptKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Request = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    RequestedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LayerKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Layer = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    LayerRepo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FilePath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Why = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Summary = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    PatchText = table.Column<string>(type: "text", nullable: true),
                    BeforePrompt = table.Column<string>(type: "text", nullable: true),
                    AfterPrompt = table.Column<string>(type: "text", nullable: true),
                    PromptDiff = table.Column<string>(type: "text", nullable: true),
                    Guard = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Problem = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PreviewJson = table.Column<string>(type: "jsonb", nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    PullRequestNumber = table.Column<int>(type: "integer", nullable: true),
                    PullRequestUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    EvalVariant = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EvalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ConfirmedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewPromptChangeRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPromptChangeRequests_Repo_CreatedAt",
                table: "ReviewPromptChangeRequests",
                columns: new[] { "Repo", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPromptChangeRequests_RunId",
                table: "ReviewPromptChangeRequests",
                column: "RunId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewPromptChangeRequests");
        }
    }
}
