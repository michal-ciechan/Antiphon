using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ReviewReplyIntentPick : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ModelOutcome",
                table: "ReviewLearnSignals",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentNote",
                table: "ReviewFindingEvents",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IntentPick",
                table: "ReviewFindingEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ModelOutcome",
                table: "ReviewLearnSignals");

            migrationBuilder.DropColumn(
                name: "IntentNote",
                table: "ReviewFindingEvents");

            migrationBuilder.DropColumn(
                name: "IntentPick",
                table: "ReviewFindingEvents");
        }
    }
}
