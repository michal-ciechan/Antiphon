using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ReviewLearnMergedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "MergedAt",
                table: "ReviewLearnProposals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MergedBy",
                table: "ReviewLearnProposals",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            // The proposals merged before: a merged one is not changed again (but by a promotion), so its last change was the merge, and its
            // provenance names the person who approved it.
            migrationBuilder.Sql("""
                UPDATE "ReviewLearnProposals"
                SET "MergedAt" = "UpdatedAt",
                    "MergedBy" = left(substring("ProvenanceJson" ->> 'merge' from '^merged after (.+) approved the `LearnProposal` gate'), 200)
                WHERE "Status" = 'merged'
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MergedAt",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "MergedBy",
                table: "ReviewLearnProposals");
        }
    }
}
