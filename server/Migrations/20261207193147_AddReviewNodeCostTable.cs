using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #152 follow-up: which table priced a node execution's cost (a Review:Providers table, or the CLI's own).</summary>
    public partial class AddReviewNodeCostTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CostTable",
                table: "ReviewNodeExecutions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CostTable",
                table: "ReviewNodeExecutions");
        }
    }
}
