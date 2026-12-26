using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class HostLoadPendingEvents : Migration
    {
        // A constant default is catalog-only, so existing events become "observed" without a rewrite. Only
        // the few still open are updated, and from then on an insert that omits the column is pending.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LoadObservationPending",
                table: "AgentTaskEvents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "AgentTaskEvents" AS e SET "LoadObservationPending" = TRUE
                WHERE e."LoadAttempt" IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM "HostLoadObservedEvents" AS o WHERE o."EventId" = e."Id");
                """);

            migrationBuilder.Sql("""ALTER TABLE "AgentTaskEvents" ALTER COLUMN "LoadObservationPending" SET DEFAULT TRUE;""");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskEvents_LoadObservationPending",
                table: "AgentTaskEvents",
                columns: new[] { "At", "Id" },
                filter: "\"LoadAttempt\" IS NOT NULL AND \"LoadObservationPending\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AgentTaskEvents_LoadObservationPending",
                table: "AgentTaskEvents");

            migrationBuilder.DropColumn(
                name: "LoadObservationPending",
                table: "AgentTaskEvents");
        }
    }
}
