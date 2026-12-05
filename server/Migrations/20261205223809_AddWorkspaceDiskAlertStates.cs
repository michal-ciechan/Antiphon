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
            throw new NotSupportedException(
                "Keep the expanded schema when rolling back the server. Dropping it would lose pending disk alerts.");
        }
    }
}
