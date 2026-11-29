using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewPackTaskBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<int>(
                name: "ReviewerAttempt",
                table: "AgentTasks",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReviewerNodeId",
                table: "AgentTasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReviewerRunId",
                table: "AgentTasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ReviewerAttempt",
                table: "AgentTasks",
                columns: new[] { "ReviewerRunId", "ReviewerNodeId", "ReviewerAttempt" },
                unique: true,
                filter: "\"ReviewerRunId\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_ReviewRuns_ReviewerRunId",
                table: "AgentTasks",
                column: "ReviewerRunId",
                principalTable: "ReviewRuns",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Reviewer task bindings cannot be discarded by a downgrade.");
        }
    }
}
