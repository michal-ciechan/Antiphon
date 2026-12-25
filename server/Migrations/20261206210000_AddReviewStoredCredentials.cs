using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewStoredCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StartedBy",
                table: "ReviewRuns",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReviewStoredCredentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    OwnerKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Owner = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BaseUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    AllowedRepos = table.Column<List<string>>(type: "text[]", nullable: false),
                    AllowedProviders = table.Column<List<string>>(type: "text[]", nullable: false),
                    AllowedBaseUrls = table.Column<List<string>>(type: "text[]", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SpendCapUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                    SpendCapDays = table.Column<int>(type: "integer", nullable: true),
                    OwnerRunsOnly = table.Column<bool>(type: "boolean", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    WrappedDataKey = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    KeyWrapper = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Last4 = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    Sha256Prefix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RotatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastTestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewStoredCredentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewStoredCredentialEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewStoredCredentialEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewStoredCredentialEvents_ReviewStoredCredentials_Creden~",
                        column: x => x.CredentialId,
                        principalTable: "ReviewStoredCredentials",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewStoredCredentialEvents_CredentialId_CreatedAt",
                table: "ReviewStoredCredentialEvents",
                columns: new[] { "CredentialId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewStoredCredentialEvents_CredentialId_RunId_Action",
                table: "ReviewStoredCredentialEvents",
                columns: new[] { "CredentialId", "RunId", "Action" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewStoredCredentials_OwnerKind_Owner",
                table: "ReviewStoredCredentials",
                columns: new[] { "OwnerKind", "Owner" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReviewStoredCredentialEvents");

            migrationBuilder.DropTable(
                name: "ReviewStoredCredentials");

            migrationBuilder.DropColumn(
                name: "StartedBy",
                table: "ReviewRuns");
        }
    }
}
