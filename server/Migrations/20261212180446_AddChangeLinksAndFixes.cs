using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddChangeLinksAndFixes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChangeFixes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: true),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FindingIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    FailedChecks = table.Column<List<string>>(type: "text[]", nullable: false),
                    StartedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Automatic = table.Column<bool>(type: "boolean", nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    AgentTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeFixes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChangeLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: false),
                    HeadRef = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    AgentTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerLogin = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeLinks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFixes_AgentTaskId",
                table: "ChangeFixes",
                column: "AgentTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeFixes_RunId_CreatedAt",
                table: "ChangeFixes",
                columns: new[] { "RunId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLinks_AgentTaskId",
                table: "ChangeLinks",
                column: "AgentTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLinks_CardId",
                table: "ChangeLinks",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLinks_OwnerLogin",
                table: "ChangeLinks",
                column: "OwnerLogin");

            migrationBuilder.CreateIndex(
                name: "IX_ChangeLinks_Repo_PrNumber",
                table: "ChangeLinks",
                columns: new[] { "Repo", "PrNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChangeFixes");

            migrationBuilder.DropTable(
                name: "ChangeLinks");
        }
    }
}
