using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Messaging.Service.Migrations;

public partial class TrackGatewayOutboundSendState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>("State", "GatewayOutboundOperations", "integer", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>("ReplyJson", "GatewayOutboundOperations", "text", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("UncertainAt", "GatewayOutboundOperations", "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("UncertaintyPublishedAt", "GatewayOutboundOperations", "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("RetryRequestedAt", "GatewayOutboundOperations", "timestamp with time zone", nullable: true);
        migrationBuilder.CreateIndex("IX_GatewayOutboundOperations_State", "GatewayOutboundOperations", "State",
            filter: "\"State\" IN (1, 2)");
        migrationBuilder.CreateIndex("IX_GatewayOutboundOperations_UncertainAt", "GatewayOutboundOperations", "UncertainAt",
            filter: "\"State\" = 0 AND \"UncertaintyPublishedAt\" IS NULL");
        migrationBuilder.CreateTable(
            name: "GatewayOutboundOperatorDecisions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OperationId = table.Column<string>(type: "text", nullable: false),
                Decision = table.Column<string>(type: "text", nullable: false),
                Actor = table.Column<string>(type: "text", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ProviderMessageId = table.Column<string>(type: "text", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GatewayOutboundOperatorDecisions", o => o.Id);
                table.ForeignKey("FK_GatewayOutboundOperatorDecisions_Operation", o => o.OperationId,
                    "GatewayOutboundOperations", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_GatewayOutboundOperatorDecisions_OperationId",
            "GatewayOutboundOperatorDecisions", "OperationId");
        migrationBuilder.Sql("""
            UPDATE "GatewayOutboundOperations"
                SET "State" = 3 WHERE "AcceptedAt" IS NOT NULL AND btrim("ProviderMessageId") <> '';
            UPDATE "GatewayOutboundOperations"
                SET "UncertainAt" = "StartedAt" WHERE "State" = 0;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE "GatewayOutboundOperations" IN ACCESS EXCLUSIVE MODE;
            DO $guard$ BEGIN
                IF EXISTS (SELECT FROM "GatewayOutboundOperations") THEN
                    RAISE EXCEPTION 'Rollback refused: GatewayOutboundOperations contains outbound dispatch evidence.';
                END IF;
            END; $guard$;
            """);
        migrationBuilder.DropIndex("IX_GatewayOutboundOperations_UncertainAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("RetryRequestedAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("UncertaintyPublishedAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("UncertainAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("ReplyJson", "GatewayOutboundOperations");
        migrationBuilder.DropTable("GatewayOutboundOperatorDecisions");
        migrationBuilder.DropIndex("IX_GatewayOutboundOperations_State", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("State", "GatewayOutboundOperations");
    }
}
