using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ReviewEvalReplyRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewEvalReplyRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EvalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Suite = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Case = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Variant = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Repeat = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CaseSnapshot = table.Column<string>(type: "text", nullable: false),
                    CaseHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SettingsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ModelCache = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CredentialProfile = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    SavedUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    RequestedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClaimedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewEvalReplyRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalReplyRuns_EvalId",
                table: "ReviewEvalReplyRuns",
                column: "EvalId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalReplyRuns_Open",
                table: "ReviewEvalReplyRuns",
                column: "CreatedAt",
                filter: "\"Status\" IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalReplyRuns_Suite_Variant",
                table: "ReviewEvalReplyRuns",
                columns: new[] { "Suite", "Variant" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewEvalReplyRuns");
        }
    }
}
