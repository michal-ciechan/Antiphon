using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class WorkerArchiveEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "WorkerEndsRecorded",
                table: "TaskRetentionArchives",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WorkerArchiveMarkedAt",
                table: "Agents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WorkerArchivedAt",
                table: "Agents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "WorkerTaskEnds",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WorkCleared = table.Column<bool>(type: "boolean", nullable: false),
                    PrunedSessionLastActivityAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerTaskEnds", x => x.TaskId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRetentionArchives_ArchivedAt_Id",
                table: "TaskRetentionArchives",
                columns: new[] { "ArchivedAt", "Id" },
                filter: "\"WorkerEndsRecorded\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkerTaskEnds_AgentId",
                table: "WorkerTaskEnds",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkerTaskEnds_SessionId",
                table: "WorkerTaskEnds",
                column: "SessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM "WorkerTaskEnds")
                       OR EXISTS (SELECT FROM "Agents" WHERE "WorkerArchiveMarkedAt" IS NOT NULL OR "WorkerArchivedAt" IS NOT NULL)
                    THEN RAISE EXCEPTION 'Cannot discard worker archive evidence';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "WorkerTaskEnds");

            migrationBuilder.DropIndex(
                name: "IX_TaskRetentionArchives_ArchivedAt_Id",
                table: "TaskRetentionArchives");

            migrationBuilder.DropColumn(
                name: "WorkerEndsRecorded",
                table: "TaskRetentionArchives");

            migrationBuilder.DropColumn(
                name: "WorkerArchiveMarkedAt",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "WorkerArchivedAt",
                table: "Agents");
        }
    }
}
