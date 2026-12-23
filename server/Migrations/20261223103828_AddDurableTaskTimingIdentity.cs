using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableTaskTimingIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "DroppedObservations",
                table: "TaskTimingSummaries",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "TimingAttempt",
                table: "AgentTaskEvents",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TimingSessionId",
                table: "AgentTaskEvents",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT FROM "TaskTimingSummaries" WHERE "DroppedObservations" <> 0)
                        OR EXISTS (SELECT FROM "AgentTaskEvents" WHERE "TimingAttempt" IS NOT NULL OR "TimingSessionId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Task timing identities or loss counts prevent downgrade';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropColumn(
                name: "DroppedObservations",
                table: "TaskTimingSummaries");

            migrationBuilder.DropColumn(
                name: "TimingAttempt",
                table: "AgentTaskEvents");

            migrationBuilder.DropColumn(
                name: "TimingSessionId",
                table: "AgentTaskEvents");
        }
    }
}
