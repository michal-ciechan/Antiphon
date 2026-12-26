using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class CompletionNoteIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_DelegationConversation",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "ConversationKey" },
                filter: "\"Origin\" = 3");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandNotifications_TaskId",
                table: "AgentTaskLandNotifications",
                column: "TaskId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SessionQueuedMessages_DelegationConversation",
                table: "SessionQueuedMessages");

            migrationBuilder.DropIndex(
                name: "IX_AgentTaskLandNotifications_TaskId",
                table: "AgentTaskLandNotifications");
        }
    }
}
