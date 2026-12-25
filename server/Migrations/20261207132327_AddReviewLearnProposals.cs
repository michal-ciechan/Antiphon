using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #191: the learn proposals table: the check and prompt changes the learn workflow made from learn signals (#190), each with its
    /// layer, file, provenance, guard refusal or gate, promotion links and pull request. Additive: one new table and its indexes.
    /// </summary>
    public partial class AddReviewLearnProposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewLearnProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LearnRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Host = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Repo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Repos = table.Column<List<string>>(type: "text[]", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Team = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CheckId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PathGlob = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    LayerKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Layer = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    LayerRepo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    FilePath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Target = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Anchor = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NormalizedKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Summary = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Why = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Change = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PatchText = table.Column<string>(type: "text", nullable: true),
                    Guard = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    GateId = table.Column<Guid>(type: "uuid", nullable: true),
                    Problem = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SignalIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    SourceThreads = table.Column<List<string>>(type: "text[]", nullable: false),
                    ProvenanceJson = table.Column<string>(type: "jsonb", nullable: true),
                    Chain = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PromptVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    EvalResult = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PromotedFrom = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    PromotedToId = table.Column<Guid>(type: "uuid", nullable: true),
                    PullRequestNumber = table.Column<int>(type: "integer", nullable: true),
                    PullRequestUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RequestedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewLearnProposals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnProposals_LearnRunId",
                table: "ReviewLearnProposals",
                column: "LearnRunId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnProposals_NormalizedKey_LayerKind",
                table: "ReviewLearnProposals",
                columns: new[] { "NormalizedKey", "LayerKind" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnProposals_Repo_CreatedAt",
                table: "ReviewLearnProposals",
                columns: new[] { "Repo", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewLearnProposals");
        }
    }
}
