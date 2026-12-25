using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceDiskAlertStates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WorkspaceDiskAlertStates",
                columns: table => new
                {
                    RunnerId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    VolumePath = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    Severity = table.Column<int>(type: "integer", nullable: false),
                    LastSampleAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Thresholds = table.Column<int>(type: "integer", nullable: false),
                    FirstLowAlertId = table.Column<Guid>(type: "uuid", nullable: true),
                    PendingAlertId = table.Column<Guid>(type: "uuid", nullable: true),
                    PendingCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingTitle = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PendingDetail = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PendingDedupKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CoalescedCount = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClaimId = table.Column<Guid>(type: "uuid", nullable: true),
                    ClaimUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceDiskAlertStates", x => new { x.RunnerId, x.VolumePath, x.Severity });
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceDiskAlertStates_Drained",
                table: "WorkspaceDiskAlertStates",
                columns: new[] { "RunnerId", "VolumePath", "Severity" },
                filter: "\"PendingAlertId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceDiskAlertStates_NextAttemptAt_PendingAlertId",
                table: "WorkspaceDiskAlertStates",
                columns: new[] { "NextAttemptAt", "PendingAlertId" },
                filter: "\"PendingAlertId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceDiskAlertStates_PendingAlertId",
                table: "WorkspaceDiskAlertStates",
                column: "PendingAlertId",
                unique: true,
                filter: "\"PendingAlertId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Hold the lock through the check and drop so a concurrent writer cannot
            // create ledger state after the empty-table check.
            migrationBuilder.Sql("""
                LOCK TABLE "WorkspaceDiskAlertStates" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "WorkspaceDiskAlertStates") THEN
                        RAISE EXCEPTION USING ERRCODE = '55000',
                            MESSAGE = 'Keep the expanded schema when rolling back a populated disk alert ledger.';
                    END IF;
                END;
                $guard$;
                """);
            migrationBuilder.DropTable(
                name: "WorkspaceDiskAlertStates");
        }
    }
}
