using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class TrackReviewHostThreadResolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ObservedResolvedThreadId",
                table: "ReviewFindings",
                type: "text",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "ReviewFindings"
                SET "ObservedResolvedThreadId" = COALESCE("ExternalThreadId", "ExternalCommentId")
                WHERE "Status" = 'Accepted'
                  AND ("ExternalThreadId" IS NOT NULL OR "ExternalCommentId" IS NOT NULL)
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ObservedResolvedThreadId",
                table: "ReviewFindings");
        }
    }
}
