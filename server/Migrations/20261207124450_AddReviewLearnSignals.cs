using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #190: a reply's classification on its finding event (intent, confidence, source, standing instruction, instruction
    /// text and scope), and the learn signals table (classified replies and people's corrections) the learn loop (#189) reads.
    /// Additive: new nullable columns, one with a false default, and a new table.
    /// </summary>
    public partial class AddReviewLearnSignals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Instruction",
                table: "ReviewFindingEvents",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstructionPath",
                table: "ReviewFindingEvents",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstructionScope",
                table: "ReviewFindingEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Intent",
                table: "ReviewFindingEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "IntentConfidence",
                table: "ReviewFindingEvents",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentSource",
                table: "ReviewFindingEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "StandingInstruction",
                table: "ReviewFindingEvents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ReviewLearnSignals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    FindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    FindingEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    FindingKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: true),
                    CheckId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StandingInstruction = table.Column<bool>(type: "boolean", nullable: false),
                    Confidence = table.Column<double>(type: "double precision", nullable: true),
                    Instruction = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ScopePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SourceUrl = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SourceCommentId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ActorLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Classifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Chain = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Provider = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CorrectsSignalId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewLearnSignals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewLearnSignals_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnSignals_FindingId_CreatedAt",
                table: "ReviewLearnSignals",
                columns: new[] { "FindingId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnSignals_Repo_CreatedAt",
                table: "ReviewLearnSignals",
                columns: new[] { "Repo", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnSignals_RunId",
                table: "ReviewLearnSignals",
                column: "RunId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewLearnSignals");

            migrationBuilder.DropColumn(
                name: "Instruction",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "InstructionPath",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "InstructionScope",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "Intent",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "IntentConfidence",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "IntentSource",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "StandingInstruction",
                table: "ReviewFindingEvents");
        }
    }
}
