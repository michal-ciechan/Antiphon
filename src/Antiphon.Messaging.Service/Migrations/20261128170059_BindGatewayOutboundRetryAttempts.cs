using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Messaging.Service.Migrations
{
    /// <inheritdoc />
    public partial class BindGatewayOutboundRetryAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "AttemptGeneration",
                table: "GatewayOutboundOperatorDecisions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AttemptGeneration",
                table: "GatewayOutboundOperations",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateIndex(
                name: "IX_GatewayOutboundOperatorDecisions_RetryAttempt",
                table: "GatewayOutboundOperatorDecisions",
                columns: new[] { "OperationId", "AttemptGeneration" },
                unique: true,
                filter: "\"Decision\" = 'RetryVerifiedNoSend' AND \"AttemptGeneration\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "GatewayOutboundOperations", "GatewayOutboundOperatorDecisions" IN ACCESS EXCLUSIVE MODE;
                DO $guard$ BEGIN
                    IF EXISTS (SELECT FROM "GatewayOutboundOperations") THEN
                        RAISE EXCEPTION 'Rollback refused: GatewayOutboundOperations contains provider attempt evidence.';
                    END IF;
                END; $guard$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_GatewayOutboundOperatorDecisions_RetryAttempt",
                table: "GatewayOutboundOperatorDecisions");

            migrationBuilder.DropColumn(
                name: "AttemptGeneration",
                table: "GatewayOutboundOperatorDecisions");

            migrationBuilder.DropColumn(
                name: "AttemptGeneration",
                table: "GatewayOutboundOperations");
        }
    }
}
