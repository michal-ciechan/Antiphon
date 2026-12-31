using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskRetentionArchives : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeleteRefusal",
                table: "TaskRetentionMarks",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TaskRetentionArchives",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RootTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    MigrationId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ProductVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    InventoryVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Members = table.Column<int>(type: "integer", nullable: false),
                    Rows = table.Column<int>(type: "integer", nullable: false),
                    Manifest = table.Column<string>(type: "jsonb", nullable: false),
                    Payload = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRetentionArchives", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRetentionArchives_ArchivedAt",
                table: "TaskRetentionArchives",
                column: "ArchivedAt");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRetentionArchives_RootTaskId",
                table: "TaskRetentionArchives",
                column: "RootTaskId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaskRetentionArchives");

            migrationBuilder.DropColumn(
                name: "DeleteRefusal",
                table: "TaskRetentionMarks");
        }
    }
}
