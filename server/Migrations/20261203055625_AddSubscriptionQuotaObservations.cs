using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionQuotaObservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SubscriptionQuotaObservations",
                columns: table => new
                {
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    SlotAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Bucket = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PrimaryDurationMinutes = table.Column<int>(type: "integer", nullable: true),
                    PrimaryRemainingPercent = table.Column<int>(type: "integer", nullable: true),
                    PrimaryResetsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SecondaryDurationMinutes = table.Column<int>(type: "integer", nullable: true),
                    SecondaryRemainingPercent = table.Column<int>(type: "integer", nullable: true),
                    SecondaryResetsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubscriptionQuotaObservations", x => new { x.BindingId, x.Generation, x.SlotAt });
                });

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionQuotaObservations_SlotAt",
                table: "SubscriptionQuotaObservations",
                column: "SlotAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "Subscription quota observations are retained during rollback. Disable collection or deploy the previous binary against the expanded schema.");
        }
    }
}
