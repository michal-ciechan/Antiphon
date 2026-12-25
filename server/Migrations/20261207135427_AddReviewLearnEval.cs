using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <summary>
    /// GitHub #192: the A/B eval gate's columns on learn proposals: the A/B suite and the proposal's own cases, the baseline and candidate evals and
    /// the candidate variant, the estimate and the spend, when it started and finished, and the outcome table. Additive: nullable or defaulted
    /// columns (existing rows get no cases and zero cost) and one index for the scheduled pass and the per-day cost cap.
    /// </summary>
    public partial class AddReviewLearnEval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EvalBaselineId",
                table: "ReviewLearnProposals",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalCandidateId",
                table: "ReviewLearnProposals",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "EvalCases",
                table: "ReviewLearnProposals",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.AddColumn<DateTime>(
                name: "EvalCompletedAt",
                table: "ReviewLearnProposals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "EvalCostUsd",
                table: "ReviewLearnProposals",
                type: "numeric(18,6)",
                precision: 18,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "EvalEstimateUsd",
                table: "ReviewLearnProposals",
                type: "numeric(18,6)",
                precision: 18,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "EvalJson",
                table: "ReviewLearnProposals",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "EvalStartedAt",
                table: "ReviewLearnProposals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalSuite",
                table: "ReviewLearnProposals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvalVariant",
                table: "ReviewLearnProposals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLearnProposals_Status_EvalStartedAt",
                table: "ReviewLearnProposals",
                columns: new[] { "Status", "EvalStartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ReviewLearnProposals_Status_EvalStartedAt",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalBaselineId",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalCandidateId",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalCases",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalCompletedAt",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalCostUsd",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalEstimateUsd",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalJson",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalStartedAt",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalSuite",
                table: "ReviewLearnProposals");

            migrationBuilder.DropColumn(
                name: "EvalVariant",
                table: "ReviewLearnProposals");
        }
    }
}
