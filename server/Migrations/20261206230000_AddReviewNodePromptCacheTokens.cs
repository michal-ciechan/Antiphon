using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>GitHub #162: a node execution's provider prompt-cache read, write and uncached input tokens.</summary>
    public partial class AddReviewNodePromptCacheTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PromptCacheReadTokens",
                table: "ReviewNodeExecutions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PromptCacheWriteTokens",
                table: "ReviewNodeExecutions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "UncachedInputTokens",
                table: "ReviewNodeExecutions",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PromptCacheReadTokens",
                table: "ReviewNodeExecutions");

            migrationBuilder.DropColumn(
                name: "PromptCacheWriteTokens",
                table: "ReviewNodeExecutions");

            migrationBuilder.DropColumn(
                name: "UncachedInputTokens",
                table: "ReviewNodeExecutions");
        }
    }
}
