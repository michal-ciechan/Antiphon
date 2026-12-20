using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewVerifyPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewVerifyPayments",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimId = table.Column<Guid>(type: "uuid", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric", nullable: false),
                    ThroughUsd = table.Column<decimal>(type: "numeric", nullable: false),
                    RunOnly = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewVerifyPayments", x => x.AttemptId);
                    table.ForeignKey(
                        name: "FK_ReviewVerifyPayments_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewVerifyPayments_RunId_ExecutionId_ThroughUsd",
                table: "ReviewVerifyPayments",
                columns: new[] { "RunId", "ExecutionId", "ThroughUsd" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "ReviewVerifyPayments" IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM "ReviewVerifyPayments") THEN
                        RAISE EXCEPTION 'Cannot remove recorded Verify payments. Keep the table on binary rollback.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "ReviewVerifyPayments");
        }
    }
}
