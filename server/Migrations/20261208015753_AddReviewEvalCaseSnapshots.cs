using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #206: an eval case run keeps its case file's text and content hash as the eval started (<c>EvalCaseSnapshot</c>,
    /// <c>EvalCaseHash</c>), and an imported eval the suite's case files it was graded against (<c>CaseSnapshotsJson</c>), so a later edit
    /// to a case never changes an eval's score. Additive: three nullable columns; existing evals score their current case files as before.
    /// </summary>
    public partial class AddReviewEvalCaseSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EvalCaseHash",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalCaseSnapshot",
                table: "ReviewRuns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CaseSnapshotsJson",
                table: "ReviewEvalImports",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EvalCaseHash",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalCaseSnapshot",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "CaseSnapshotsJson",
                table: "ReviewEvalImports");
        }
    }
}
