using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #157: the credential profile on a review run and on each node execution, with an index for a profile's spend.</summary>
    public partial class AddReviewCredentialProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CredentialProfile",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CredentialProfile",
                table: "ReviewNodeExecutions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewNodeExecutions_CredentialProfile_CompletedAt",
                table: "ReviewNodeExecutions",
                columns: new[] { "CredentialProfile", "CompletedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ReviewNodeExecutions_CredentialProfile_CompletedAt",
                table: "ReviewNodeExecutions");

            migrationBuilder.DropColumn(
                name: "CredentialProfile",
                table: "ReviewNodeExecutions");

            migrationBuilder.DropColumn(
                name: "CredentialProfile",
                table: "ReviewRuns");
        }
    }
}
