using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class IndexTaskRetentionReferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_WithTaskReferences",
                table: "AgentTasks",
                column: "Id",
                filter: "\"FollowUpOfTaskId\" IS NOT NULL OR \"RepairSourceTaskId\" IS NOT NULL OR \"ReviewSubjectTaskId\" IS NOT NULL\nOR \"VerificationSubjectTaskId\" IS NOT NULL OR \"WorktreeBaseTaskId\" IS NOT NULL\nOR \"RequestedWorktreeBaseTaskId\" IS NOT NULL OR \"WorktreeBasePreviewJson\" IS NOT NULL\nOR \"VerificationAdmissionJson\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandNotifications_WithSnapshot",
                table: "AgentTaskLandNotifications",
                column: "TaskId",
                filter: "\"CompletionSnapshotJson\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AgentTasks_WithTaskReferences",
                table: "AgentTasks");

            migrationBuilder.DropIndex(
                name: "IX_AgentTaskLandNotifications_WithSnapshot",
                table: "AgentTaskLandNotifications");
        }
    }
}
