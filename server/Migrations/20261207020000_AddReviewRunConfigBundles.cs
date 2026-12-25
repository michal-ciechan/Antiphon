using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #174: <c>ReviewRuns.ConfigBundles</c> (jsonb), the layer bundles a run resolved at intake (org, team, facet and repo
    /// bundles with their commits and hashes, the team and facets chosen, what was left out). Null for runs with no bundle configured.
    /// </summary>
    public partial class AddReviewRunConfigBundles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigBundles",
                table: "ReviewRuns",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConfigBundles",
                table: "ReviewRuns");
        }
    }
}