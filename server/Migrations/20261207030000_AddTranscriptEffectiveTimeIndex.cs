using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    public partial class AddTranscriptEffectiveTimeIndex : Migration
    {
        private const string IndexName = "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp";
        private const string CleanupName = IndexName + "_invalid";
        private const string Procedure = "docs/database-migrations.md#transcript-effective-time-index";

        private const string ReadCandidate = $$"""
            SELECT c.oid, n.nspname AS schema_name, c.relkind, c.relowner, i.indrelid,
                t.oid AS expected_table, t.relowner AS expected_owner, t.relnamespace AS table_namespace,
                i.indisvalid, i.indisready, i.indislive, i.indisunique, i.indisexclusion,
                pg_get_indexdef(i.indexrelid) AS definition,
                (c.relkind = 'i' AND c.relowner = t.relowner AND c.relnamespace = t.relnamespace
                    AND i.indrelid = t.oid AND a.amname = 'btree'
                    AND NOT i.indisunique AND NOT i.indisexclusion
                    AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
                    AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
                    AND session_opc.opcnamespace = 'pg_catalog'::regnamespace
                    AND session_opc.opcname = 'uuid_ops'
                    AND timestamp_opc.opcnamespace = 'pg_catalog'::regnamespace
                    AND timestamp_opc.opcname = 'timestamptz_ops'
                    AND pg_get_indexdef(i.indexrelid, 1, false) = '"AgentSessionId"'
                    AND pg_get_indexdef(i.indexrelid, 2, false) = 'COALESCE("Timestamp", "CreatedAt")'
                    AND pg_get_expr(i.indexprs, i.indrelid) = 'COALESCE("Timestamp", "CreatedAt")') IS TRUE AS matches
            INTO candidate
            FROM pg_class t
            JOIN pg_namespace n ON n.oid = t.relnamespace
            LEFT JOIN pg_class c ON c.relnamespace = t.relnamespace AND c.relname = '{{IndexName}}'
            LEFT JOIN pg_index i ON i.indexrelid = c.oid
            LEFT JOIN pg_am a ON a.oid = c.relam
            LEFT JOIN pg_opclass session_opc ON session_opc.oid = i.indclass[0]
            LEFT JOIN pg_opclass timestamp_opc ON timestamp_opc.oid = i.indclass[1]
            WHERE t.oid = '"TranscriptEntries"'::regclass;
            """;

        private const string RefuseUnsafeIndex = $$"""
            IF candidate.oid IS NOT NULL THEN
                IF NOT candidate.matches THEN
                    RAISE EXCEPTION 'Transcript effective-time index {{IndexName}} does not match the expected identity. See {{Procedure}}.'
                        USING DETAIL = format('oid=%s kind=%s table=%s expected_table=%s owner=%s expected_owner=%s indisunique=%s indisexclusion=%s definition=%s',
                            candidate.oid, candidate.relkind, candidate.indrelid, candidate.expected_table,
                            candidate.relowner, candidate.expected_owner, candidate.indisunique,
                            candidate.indisexclusion, candidate.definition);
                END IF;
                IF NOT (candidate.indisvalid AND candidate.indisready AND candidate.indislive) THEN
                    RAISE EXCEPTION 'Transcript effective-time index {{IndexName}} is unusable (indisvalid=%, indisready=%, indislive=%). See {{Procedure}}.',
                        candidate.indisvalid, candidate.indisready, candidate.indislive;
                END IF;
            END IF;
            """;

        // A session can lower the limit (including to zero), but can never raise the production bound.
        private const string ReadInlineLimit = """
            inline_limit := LEAST(100000, GREATEST(0, COALESCE(
                NULLIF(current_setting('antiphon.transcript_index_inline_rows', true), '')::integer, 100000)));
            """;

        private static string RequireSmallTable(string action) => $$"""
            IF (SELECT count(*) FROM (SELECT 1 FROM "TranscriptEntries" LIMIT inline_limit + 1) AS bounded)
                > inline_limit THEN
                RAISE EXCEPTION 'TranscriptEntries is above the inline limit (% rows) for {{action}} of {{IndexName}}. See {{Procedure}}.',
                    inline_limit;
            END IF;
            """;

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($$"""
                DO $index$
                DECLARE
                    candidate record;
                    inline_limit integer;
                BEGIN
                    {{ReadCandidate}}
                    {{RefuseUnsafeIndex}}
                    IF candidate.oid IS NOT NULL THEN
                        RETURN;
                    END IF;
                    IF EXISTS (
                        SELECT 1 FROM pg_class
                        WHERE relnamespace = candidate.table_namespace AND relname = '{{CleanupName}}'
                    ) THEN
                        RAISE EXCEPTION 'Legacy transcript index name {{CleanupName}} is occupied. See {{Procedure}}.';
                    END IF;

                    {{ReadInlineLimit}}
                    SET LOCAL lock_timeout = '2s';
                    {{RequireSmallTable("creation")}}
                    -- Freeze the row bound before building. EF already holds its migration history lock.
                    LOCK TABLE "TranscriptEntries" IN SHARE MODE;
                    {{ReadCandidate}}
                    {{RefuseUnsafeIndex}}
                    IF candidate.oid IS NOT NULL THEN
                        RETURN;
                    END IF;
                    {{RequireSmallTable("creation")}}
                    CREATE INDEX "{{IndexName}}"
                    ON "TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));
                END;
                $index$;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($$"""
                DO $index$
                DECLARE
                    candidate record;
                    inline_limit integer;
                BEGIN
                    {{ReadCandidate}}
                    {{RefuseUnsafeIndex}}
                    IF candidate.oid IS NULL THEN
                        RETURN;
                    END IF;

                    {{ReadInlineLimit}}
                    SET LOCAL lock_timeout = '2s';
                    {{RequireSmallTable("removal")}}
                    -- Lock the owning table and recheck identity before a name-based drop.
                    LOCK TABLE "TranscriptEntries" IN ACCESS EXCLUSIVE MODE;
                    {{ReadCandidate}}
                    {{RefuseUnsafeIndex}}
                    IF candidate.oid IS NULL THEN
                        RETURN;
                    END IF;
                    {{RequireSmallTable("removal")}}
                    EXECUTE format('DROP INDEX %I.%I', candidate.schema_name, '{{IndexName}}');
                END;
                $index$;
                """);
        }
    }
}
