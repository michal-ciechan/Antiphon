using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddByoaKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ByoaKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Prefix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    KeyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ScopesJson = table.Column<string>(type: "jsonb", nullable: false),
                    OwnerLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    OwnerIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    OwnerDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OwnerIssuer = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    RepositoryKeysJson = table.Column<string>(type: "jsonb", nullable: true),
                    RateLimitPerMinute = table.Column<int>(type: "integer", nullable: false),
                    OneOff = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RequestCount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ByoaKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ByoaKeyRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KeyId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Method = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    StatusCode = table.Column<int>(type: "integer", nullable: false),
                    Scope = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReviewRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ByoaKeyRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ByoaKeyRequests_ByoaKeys_KeyId",
                        column: x => x.KeyId,
                        principalTable: "ByoaKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ByoaKeyRequests_KeyId_At",
                table: "ByoaKeyRequests",
                columns: new[] { "KeyId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ByoaKeyRequests_ReviewRunId_At",
                table: "ByoaKeyRequests",
                columns: new[] { "ReviewRunId", "At" },
                filter: "\"ReviewRunId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ByoaKeys_KeyHash",
                table: "ByoaKeys",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ByoaKeys_OwnerLogin_CreatedAt",
                table: "ByoaKeys",
                columns: new[] { "OwnerLogin", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ByoaKeys_Prefix",
                table: "ByoaKeys",
                column: "Prefix");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ByoaKeyRequests");

            migrationBuilder.DropTable(
                name: "ByoaKeys");
        }
    }
}
