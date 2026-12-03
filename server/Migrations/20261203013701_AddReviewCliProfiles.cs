using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewCliProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CliProfile",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CliName",
                table: "ReviewNodeExecutions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CliVersion",
                table: "ReviewNodeExecutions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CliProfile",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "CliName",
                table: "ReviewNodeExecutions");

            migrationBuilder.DropColumn(
                name: "CliVersion",
                table: "ReviewNodeExecutions");
        }
    }
}
