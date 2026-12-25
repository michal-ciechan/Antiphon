using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class RestrictCapabilityScopeDelete : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // CARD-2315 D-4: before the scope foreign keys become RESTRICT, revoke every live grant an earlier board or
            // project delete already widened (SET NULL cleared a scope its audit trail records), and every live grant
            // with a null scope whose issued scope cannot be read: no Issued event with an intact tail, where a detail
            // at the 4000-byte cap counts as possibly truncated (CARD-2633: the C# writer caps UTF-16 units, and
            // octet_length is never fewer, while length() counts code points and reads a capped astral detail as short).
            // A grant issued unscoped stays live. Each revoked row gets exactly one Revoked event. Down never
            // un-revokes: that would widen again.
            migrationBuilder.Sql("""
                WITH candidates AS (
                    SELECT c."Id"
                    FROM "DelegationCapabilities" AS c
                    WHERE c."RevokedAt" IS NULL
                      AND (c."BoardId" IS NULL OR c."ProjectId" IS NULL)
                      AND (
                        NOT EXISTS (
                            SELECT 1 FROM "DelegationCapabilityEvents" AS e
                            WHERE e."CapabilityId" = c."Id" AND e."Type" = 0
                              AND octet_length(e."Detail") < 4000
                              AND e."Detail" ~ '; boardId=[0-9a-f-]*; projectId=[0-9a-f-]*$')
                        OR EXISTS (
                            SELECT 1 FROM "DelegationCapabilityEvents" AS e
                            CROSS JOIN LATERAL regexp_match(e."Detail", '; boardId=([0-9a-f-]*); projectId=([0-9a-f-]*)$') AS m
                            WHERE e."CapabilityId" = c."Id"
                              AND ((c."BoardId" IS NULL AND m[1] <> '') OR (c."ProjectId" IS NULL AND m[2] <> '')))
                      )
                ),
                revoked AS (
                    UPDATE "DelegationCapabilities" AS c SET "RevokedAt" = now()
                    FROM candidates
                    WHERE c."Id" = candidates."Id" AND c."RevokedAt" IS NULL
                    RETURNING c."Id", c."Name", c."RevokedAt"
                )
                INSERT INTO "DelegationCapabilityEvents" ("Id", "CapabilityId", "Type", "Detail", "At")
                SELECT gen_random_uuid(), r."Id", 2, 'name=' || r."Name" || '; reason=scope-deleted-before-card-2315', r."RevokedAt"
                FROM revoked AS r;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_DelegationCapabilities_Boards_BoardId",
                table: "DelegationCapabilities");

            migrationBuilder.DropForeignKey(
                name: "FK_DelegationCapabilities_Projects_ProjectId",
                table: "DelegationCapabilities");

            migrationBuilder.AddForeignKey(
                name: "FK_DelegationCapabilities_Boards_BoardId",
                table: "DelegationCapabilities",
                column: "BoardId",
                principalTable: "Boards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DelegationCapabilities_Projects_ProjectId",
                table: "DelegationCapabilities",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DelegationCapabilities_Boards_BoardId",
                table: "DelegationCapabilities");

            migrationBuilder.DropForeignKey(
                name: "FK_DelegationCapabilities_Projects_ProjectId",
                table: "DelegationCapabilities");

            migrationBuilder.AddForeignKey(
                name: "FK_DelegationCapabilities_Boards_BoardId",
                table: "DelegationCapabilities",
                column: "BoardId",
                principalTable: "Boards",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DelegationCapabilities_Projects_ProjectId",
                table: "DelegationCapabilities",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
