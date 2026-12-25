using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ClaimReviewPollingCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.CreateTable(
                name: "ReviewPollingCommandClaims",
                columns: table => new
                {
                    RepositoryKey = table.Column<string>(type: "text", nullable: false),
                    CommentId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewPollingCommandClaims", x => new { x.RepositoryKey, x.CommentId });
                });

            // The landed writer used a status the previous server could not materialize.
            migrationBuilder.Sql("""
                UPDATE "ReviewNodeExecutions"
                SET "Status" = 'Skipped', "Outcome" = 'superseded'
                WHERE "Status" = 'Superseded';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Review polling command claims cannot be discarded by a downgrade.");
        }
    }
}
