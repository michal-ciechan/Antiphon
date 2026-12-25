using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #155: a finding's verifier facts score, which score decided its placement, and the placement.</summary>
    public partial class AddReviewFindingPlacement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PlacedBy",
                table: "ReviewFindings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Placement",
                table: "ReviewFindings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "VerifierFacts",
                table: "ReviewFindings",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PlacedBy",
                table: "ReviewFindings");

            migrationBuilder.DropColumn(
                name: "Placement",
                table: "ReviewFindings");

            migrationBuilder.DropColumn(
                name: "VerifierFacts",
                table: "ReviewFindings");
        }
    }
}
