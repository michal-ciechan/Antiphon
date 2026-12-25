using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class TeamHomeFlows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ArchitectureReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    StageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Reviewer = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Actor = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Decision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RequirePerson = table.Column<bool>(type: "boolean", nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PlanPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PlanRevision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PlanContent = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ArchitectureReviews", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChangeFlows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OwnerLogin = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    FlowName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Layer = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Location = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Revision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DefinitionJson = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Unsure = table.Column<bool>(type: "boolean", nullable: false),
                    OverrideFlow = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OverrideBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    FactsJson = table.Column<string>(type: "text", nullable: true),
                    Problems = table.Column<string>(type: "text", nullable: true),
                    PrState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    CurrentStage = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CurrentState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    WaitingOnPerson = table.Column<bool>(type: "boolean", nullable: false),
                    WaitingOn = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    ArchitecturePending = table.Column<bool>(type: "boolean", nullable: false),
                    StripJson = table.Column<string>(type: "text", nullable: true),
                    StripAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeFlows", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlanComments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Root = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    File = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Section = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Revision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Body = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                    Author = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlanComments", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ArchitectureReviews_CardId",
                table: "ArchitectureReviews",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_ArchitectureReviews_Repo_PrNumber",
                table: "ArchitectureReviews",
                columns: new[] { "Repo", "PrNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFlows_Active_FlowName",
                table: "ChangeFlows",
                columns: new[] { "Active", "FlowName" });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFlows_CardId",
                table: "ChangeFlows",
                column: "CardId",
                unique: true,
                filter: "\"CardId\" IS NOT NULL AND \"PrNumber\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFlows_OwnerLogin",
                table: "ChangeFlows",
                column: "OwnerLogin");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFlows_Repo_PrNumber",
                table: "ChangeFlows",
                columns: new[] { "Repo", "PrNumber" },
                unique: true,
                filter: "\"PrNumber\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PlanComments_Root_File_CreatedAt",
                table: "PlanComments",
                columns: new[] { "Root", "File", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ArchitectureReviews");

            migrationBuilder.DropTable(
                name: "ChangeFlows");

            migrationBuilder.DropTable(
                name: "PlanComments");
        }
    }
}
