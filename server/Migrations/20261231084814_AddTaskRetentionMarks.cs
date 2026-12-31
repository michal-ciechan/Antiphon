using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskRetentionMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TaskRetentionMarks",
                columns: table => new
                {
                    RootTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    MarkedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeleteAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    InventoryVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Members = table.Column<int>(type: "integer", nullable: false),
                    EstimatedBytes = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRetentionMarks", x => x.RootTaskId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRetentionMarks_DeleteAfter",
                table: "TaskRetentionMarks",
                column: "DeleteAfter");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaskRetentionMarks");
        }
    }
}
