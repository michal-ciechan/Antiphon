using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AcknowledgeReviewPollingCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // GH-56 S1 (D-4): a claimed command keeps its reply until it is acknowledged. Existing claims
            // get a null Reply, so they stay acknowledged-as-before and are never resent.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<int>(
                name: "AckAttempts",
                table: "ReviewPollingCommandClaims",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "AcknowledgedAt",
                table: "ReviewPollingCommandClaims",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ClaimedAt",
                table: "ReviewPollingCommandClaims",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PrNumber",
                table: "ReviewPollingCommandClaims",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reply",
                table: "ReviewPollingCommandClaims",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Pending review polling acknowledgements cannot be discarded by a downgrade.");
        }
    }
}
