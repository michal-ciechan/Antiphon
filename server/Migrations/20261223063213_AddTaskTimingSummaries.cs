using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskTimingSummaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TaskTimingSummaries",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    Truncated = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskTimingSummaries", x => x.TaskId);
                    table.CheckConstraint("CK_TaskTimingSummaries_Payload", "octet_length(\"Payload\") <= 65536");
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskTimingSummaries_CompletedAt",
                table: "TaskTimingSummaries",
                column: "CompletedAt");

            migrationBuilder.CreateIndex(
                name: "IX_TaskTimingSummaries_ProjectId_UpdatedAt",
                table: "TaskTimingSummaries",
                columns: new[] { "ProjectId", "UpdatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT FROM "TaskTimingSummaries") THEN
                        RAISE EXCEPTION 'Retained task timing summaries prevent downgrade';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "TaskTimingSummaries");
        }
    }
}
