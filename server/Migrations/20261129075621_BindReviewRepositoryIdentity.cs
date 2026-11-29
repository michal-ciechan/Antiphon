using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class BindReviewRepositoryIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<string>(
                name: "ProviderRepositoryKey",
                table: "ReviewSubjects",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewSubjects_ProviderRepositoryKey",
                table: "ReviewSubjects",
                column: "ProviderRepositoryKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Review repository identities cannot be discarded by a downgrade.");
        }
    }
}
