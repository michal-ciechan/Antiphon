using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class PersistDirectReplyPublications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DirectReplyPendingPublicationJson",
                table: "SessionQueuedMessages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DirectReplyPublishedAt",
                table: "SessionQueuedMessages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_PendingDirectPublications",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "Id" },
                filter: "\"DirectReplyPendingPublicationJson\" IS NOT NULL");

            // The cutover is set after this migration and the old publishers are stopped.
            // A completed historical frontier proves publication by this observation time.
            migrationBuilder.Sql("""
                UPDATE "SessionQueuedMessages"
                    SET "DirectReplyPublishedAt" = CURRENT_TIMESTAMP
                    WHERE "ChannelReplySettledAt" IS NOT NULL
                      AND "DirectReplyThroughSequence" IS NOT NULL
                      AND "DirectReplyPendingThroughSequence" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "SessionQueuedMessages" IN ACCESS EXCLUSIVE MODE;
                DO $guard$ BEGIN
                    IF EXISTS (SELECT FROM "SessionQueuedMessages"
                        WHERE "DirectReplyPendingPublicationJson" IS NOT NULL OR "DirectReplyPublishedAt" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Rollback refused: SessionQueuedMessages contains direct publication evidence.';
                    END IF;
                END; $guard$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_SessionQueuedMessages_PendingDirectPublications",
                table: "SessionQueuedMessages");

            migrationBuilder.DropColumn(
                name: "DirectReplyPendingPublicationJson",
                table: "SessionQueuedMessages");

            migrationBuilder.DropColumn(
                name: "DirectReplyPublishedAt",
                table: "SessionQueuedMessages");
        }
    }
}
