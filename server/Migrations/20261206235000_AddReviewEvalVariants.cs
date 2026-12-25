using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewEvalVariants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EvalCase",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalId",
                table: "ReviewRuns",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EvalRepeat",
                table: "ReviewRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalSuite",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalVariant",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RunOverrides",
                table: "ReviewRuns",
                type: "jsonb",
                nullable: true);

            // GitHub #165: label the eval case runs made before the labels existed from their first iteration's trigger
            // (eval:<id>:<suite>/<case>), so the eval list, filters and comparison see them too.
            migrationBuilder.Sql("""
                UPDATE "ReviewRuns" AS r
                SET "EvalId" = substring(i."Trigger" from '^eval:([^:]+):'),
                    "EvalSuite" = substring(i."Trigger" from '^eval:[^:]+:([^/]+)/'),
                    "EvalCase" = substring(i."Trigger" from '^eval:[^:]+:[^/]+/(.+)$'),
                    "EvalRepeat" = 1
                FROM "ReviewIterations" AS i
                WHERE i."RunId" = r."Id" AND i."Iteration" = 1 AND i."Trigger" ~ '^eval:[^:]+:[^/]+/.+$' AND r."EvalId" IS NULL;
                """);

            migrationBuilder.CreateTable(
                name: "ReviewEvalImports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EvalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Suite = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Variant = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Source = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceEvalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BundleJson = table.Column<string>(type: "jsonb", nullable: false),
                    Cases = table.Column<int>(type: "integer", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    ImportedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ImportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewEvalImports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewEvalVariants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewEvalVariants", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_EvalId",
                table: "ReviewRuns",
                column: "EvalId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_EvalSuite_EvalVariant",
                table: "ReviewRuns",
                columns: new[] { "EvalSuite", "EvalVariant" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalImports_EvalId",
                table: "ReviewEvalImports",
                column: "EvalId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalImports_Suite_Variant",
                table: "ReviewEvalImports",
                columns: new[] { "Suite", "Variant" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvalVariants_Name",
                table: "ReviewEvalVariants",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewEvalImports");

            migrationBuilder.DropTable(
                name: "ReviewEvalVariants");

            migrationBuilder.DropIndex(
                name: "IX_ReviewRuns_EvalId",
                table: "ReviewRuns");

            migrationBuilder.DropIndex(
                name: "IX_ReviewRuns_EvalSuite_EvalVariant",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalCase",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalId",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalRepeat",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalSuite",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "EvalVariant",
                table: "ReviewRuns");

            migrationBuilder.DropColumn(
                name: "RunOverrides",
                table: "ReviewRuns");
        }
    }
}
