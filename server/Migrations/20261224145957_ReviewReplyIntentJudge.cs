using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ReviewReplyIntentJudge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "JudgementJson",
                table: "ReviewLearnSignals",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Option",
                table: "ReviewLearnSignals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OptionSet",
                table: "ReviewLearnSignals",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentJudgementJson",
                table: "ReviewFindingEvents",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentOption",
                table: "ReviewFindingEvents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentOptionSet",
                table: "ReviewFindingEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "JudgementJson",
                table: "ReviewLearnSignals");

            migrationBuilder.DropColumn(
                name: "Option",
                table: "ReviewLearnSignals");

            migrationBuilder.DropColumn(
                name: "OptionSet",
                table: "ReviewLearnSignals");

            migrationBuilder.DropColumn(
                name: "IntentJudgementJson",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "IntentOption",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "IntentOptionSet",
                table: "ReviewFindingEvents");
        }
    }
}
