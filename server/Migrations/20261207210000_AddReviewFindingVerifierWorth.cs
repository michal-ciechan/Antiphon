using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #155 follow-up: a finding's verifier worth score, for the round row's FactsBlock rule.</summary>
    public partial class AddReviewFindingVerifierWorth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "VerifierWorth",
                table: "ReviewFindings",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VerifierWorth",
                table: "ReviewFindings");
        }
    }
}
