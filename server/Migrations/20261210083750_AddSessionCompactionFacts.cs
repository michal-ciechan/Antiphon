using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionCompactionFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SessionCompactionFacts",
                columns: table => new
                {
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    NewestActivityAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CooldownSignalAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CoveredThroughSequence = table.Column<long>(type: "bigint", nullable: false),
                    AdditiveSequence = table.Column<long>(type: "bigint", nullable: true),
                    AdditiveTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AdditiveKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    AdditiveInputTokens = table.Column<int>(type: "integer", nullable: true),
                    AdditiveOutputTokens = table.Column<int>(type: "integer", nullable: true),
                    AdditiveCacheReadTokens = table.Column<int>(type: "integer", nullable: true),
                    AdditiveCacheCreationTokens = table.Column<int>(type: "integer", nullable: true),
                    AdditiveModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AdditiveIsApiError = table.Column<bool>(type: "boolean", nullable: true),
                    AdditiveModelCalls = table.Column<int>(type: "integer", nullable: true),
                    TurnSumSequence = table.Column<long>(type: "bigint", nullable: true),
                    TurnSumTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TurnSumKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    TurnSumInputTokens = table.Column<int>(type: "integer", nullable: true),
                    TurnSumOutputTokens = table.Column<int>(type: "integer", nullable: true),
                    TurnSumCacheReadTokens = table.Column<int>(type: "integer", nullable: true),
                    TurnSumCacheCreationTokens = table.Column<int>(type: "integer", nullable: true),
                    TurnSumModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TurnSumIsApiError = table.Column<bool>(type: "boolean", nullable: true),
                    TurnSumModelCalls = table.Column<int>(type: "integer", nullable: true),
                    SequenceInvalidatorSequence = table.Column<long>(type: "bigint", nullable: true),
                    SequenceInvalidatorTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SequenceInvalidatorKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    SequenceInvalidatorIsClear = table.Column<bool>(type: "boolean", nullable: false),
                    TimeInvalidatorSequence = table.Column<long>(type: "bigint", nullable: true),
                    TimeInvalidatorTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TimeInvalidatorKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    TimeInvalidatorIsClear = table.Column<bool>(type: "boolean", nullable: false),
                    AutoBySequence = table.Column<long>(type: "bigint", nullable: true),
                    AutoBySequenceAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AutoByTimeSequence = table.Column<long>(type: "bigint", nullable: true),
                    AutoByTimeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionCompactionFacts", x => x.AgentSessionId);
                    table.ForeignKey(
                        name: "FK_SessionCompactionFacts_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SessionCompactionFacts");
        }
    }
}
