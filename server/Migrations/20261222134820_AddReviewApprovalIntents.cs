using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewApprovalIntents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewApprovalIntents",
                columns: table => new
                {
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Required = table.Column<bool>(type: "boolean", nullable: false),
                    HostId = table.Column<string>(type: "text", nullable: false),
                    RepositoryKey = table.Column<string>(type: "text", nullable: false),
                    Repo = table.Column<string>(type: "text", nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: false),
                    Sha = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    TargetUrl = table.Column<string>(type: "text", nullable: true),
                    Delivery = table.Column<string>(type: "text", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UncertainUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AuditKey = table.Column<Guid>(type: "uuid", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewApprovalIntents", x => x.Sequence);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewApprovalIntents_NextAttemptAt_Sequence",
                table: "ReviewApprovalIntents",
                columns: new[] { "NextAttemptAt", "Sequence" },
                filter: "\"NextAttemptAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewApprovalIntents_RepositoryKey_Sha_Sequence",
                table: "ReviewApprovalIntents",
                columns: new[] { "RepositoryKey", "Sha", "Sequence" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewApprovalIntents_RunId_Iteration_ExecutionId",
                table: "ReviewApprovalIntents",
                columns: new[] { "RunId", "Iteration", "ExecutionId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewApprovalIntents");
        }
    }
}
