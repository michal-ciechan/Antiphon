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
        migrationBuilder.Sql("""
            UPDATE "GatewayOutboundOperations"
                SET "State" = 3 WHERE "AcceptedAt" IS NOT NULL;
            UPDATE "GatewayOutboundOperations"
                SET "UncertainAt" = "StartedAt" WHERE "AcceptedAt" IS NULL;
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
        migrationBuilder.DropColumn("RetryRequestedAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("UncertaintyPublishedAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("UncertainAt", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("ReplyJson", "GatewayOutboundOperations");
        migrationBuilder.DropColumn("State", "GatewayOutboundOperations");
    }
}
