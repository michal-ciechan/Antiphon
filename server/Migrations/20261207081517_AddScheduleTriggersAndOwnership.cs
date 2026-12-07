using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleTriggersAndOwnership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CreatorAgentId",
                table: "Schedules",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatorByoaKeyId",
                table: "Schedules",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CreatorEndNote",
                table: "Schedules",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatorEndedAt",
                table: "Schedules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CreatorKind",
                table: "Schedules",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CreatorLogin",
                table: "Schedules",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatorSessionId",
                table: "Schedules",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreatorTaskId",
                table: "Schedules",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OnCreatorEnd",
                table: "Schedules",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PendingEventJson",
                table: "Schedules",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SkipIfActive",
                table: "Schedules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TriggerEvent",
                table: "Schedules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TriggerFilter",
                table: "Schedules",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TriggerOnce",
                table: "Schedules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TriggerSubject",
                table: "Schedules",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WaitForIdle",
                table: "Schedules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "EventJson",
                table: "ScheduleFires",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerLogin",
                table: "Agents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_CreatorByoaKeyId",
                table: "Schedules",
                column: "CreatorByoaKeyId");

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_CreatorTaskId",
                table: "Schedules",
                column: "CreatorTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_TriggerEvent_TriggerSubject",
                table: "Schedules",
                columns: new[] { "TriggerEvent", "TriggerSubject" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Schedules_CreatorByoaKeyId",
                table: "Schedules");

            migrationBuilder.DropIndex(
                name: "IX_Schedules_CreatorTaskId",
                table: "Schedules");

            migrationBuilder.DropIndex(
                name: "IX_Schedules_TriggerEvent_TriggerSubject",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorAgentId",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorByoaKeyId",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorEndNote",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorEndedAt",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorKind",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorLogin",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorSessionId",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "CreatorTaskId",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "OnCreatorEnd",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "PendingEventJson",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "SkipIfActive",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "TriggerEvent",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "TriggerFilter",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "TriggerOnce",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "TriggerSubject",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "WaitForIdle",
                table: "Schedules");

            migrationBuilder.DropColumn(
                name: "EventJson",
                table: "ScheduleFires");

            migrationBuilder.DropColumn(
                name: "OwnerLogin",
                table: "Agents");
        }
    }
}
