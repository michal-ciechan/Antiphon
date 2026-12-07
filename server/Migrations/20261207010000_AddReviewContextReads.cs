using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #172: the files reviewers opened or searched per run iteration and group, read from their retained transcripts,
    /// with whether their pack held each one. The context plan reads a repo's missed files as candidates on later runs.
    /// </summary>
    public partial class AddReviewContextReads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewContextReads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    Repo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    GroupKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Reads = table.Column<int>(type: "integer", nullable: false),
                    Greps = table.Column<int>(type: "integer", nullable: false),
                    InPack = table.Column<bool>(type: "boolean", nullable: false),
                    PlanDecision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewContextReads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewContextReads_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewContextReads_Repo_CreatedAt",
                table: "ReviewContextReads",
                columns: new[] { "Repo", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewContextReads_RunId_Iteration",
                table: "ReviewContextReads",
                columns: new[] { "RunId", "Iteration" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewContextReads");
        }
    }
}
