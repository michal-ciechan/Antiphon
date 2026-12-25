using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #158: the fingerprints of the keys a review node execution's model calls used (never a key), for audit.</summary>
    public partial class AddReviewCredentialFingerprints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CredentialFingerprint",
                table: "ReviewNodeExecutions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CredentialFingerprint",
                table: "ReviewNodeExecutions");
        }
    }
}
