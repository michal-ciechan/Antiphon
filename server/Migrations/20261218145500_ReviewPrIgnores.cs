using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ReviewPrIgnores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewPrIgnores",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PrKey = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    IgnoredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    GateId = table.Column<Guid>(type: "uuid", nullable: true),
                    WasAssigned = table.Column<bool>(type: "boolean", nullable: false),
                    WasNamed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewPrIgnores", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPrIgnores_Login",
                table: "ReviewPrIgnores",
                column: "Login");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPrIgnores_PrKey_Login",
                table: "ReviewPrIgnores",
                columns: new[] { "PrKey", "Login" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewPrIgnores");
        }
    }
}
