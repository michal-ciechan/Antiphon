using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #204: learn proposals record the layer their file was written to when Review:Learn:TargetLayer or TargetBundle sends it above
    /// the signals' layer, and why auto-merge never applies to them (a locked or requiresHuman check touched). Additive: two nullable
    /// columns; existing rows read as written on their own layer with no block.
    /// </summary>
    public partial class AddReviewLearnTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AutoMergeBlock",
                table: "ReviewLearnProposals",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetLayer",
                table: "ReviewLearnProposals",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoMergeBlock",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "TargetLayer",
                table: "ReviewLearnProposals");
        }
    }
}
