using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    public partial class AddTranscriptEffectiveTimeIndex : Migration
    {
        private const string IndexName = "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp";
        private const string CleanupName = IndexName + "_invalid";
        private const string Procedure = "docs/database-migrations.md#transcript-effective-time-index";
        private const int InlineSizeLimitBytes = 8 * 1024 * 1024;
        private const int InlineRowLimit = 100_000;

        private const string LockTimeout = "SET LOCAL lock_timeout = '2s';";
        private const string StatementTimeout = "SET LOCAL statement_timeout = '5s';";
        private const string ResetTimeouts = """
            SET LOCAL statement_timeout TO DEFAULT;
            SET LOCAL lock_timeout TO DEFAULT;
            """;

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // One EF transaction applies every later migration. The 5s budget bounds the inline
            // build only. Adopting a valid index stays outside it, so a stall on the catalog read
            // does not cancel the transaction.
            migrationBuilder.Sql(LockTimeout);
            migrationBuilder.Sql(AdoptSql);
            migrationBuilder.Sql("""
                DO $arm$
                BEGIN
                    IF current_setting('antiphon.transcript_index_adopted', true) IS DISTINCT FROM '1' THEN
                        PERFORM set_config('statement_timeout', '5s', true);
                    END IF;
                END
                $arm$;
                """);
            migrationBuilder.Sql(BuildSql);
            // Later migrations in the EF transaction use the connection defaults.
            migrationBuilder.Sql(ResetTimeouts);
        }

        private const string AdoptSql = $$"""
            DO $adopt$
            DECLARE
                target_table regclass;
                table_namespace oid;
                candidate record;
            BEGIN
                PERFORM set_config('antiphon.transcript_index_adopted', '0', true);
                LOCK TABLE "TranscriptEntries" IN ACCESS SHARE MODE;
                target_table := '"TranscriptEntries"'::regclass;
                SELECT relnamespace INTO table_namespace FROM pg_class WHERE oid = target_table;

                WITH index_identity AS (
                    SELECT c.oid, c.relname, n.nspname, c.relkind, c.relowner, i.indrelid,
                        i.indisvalid, i.indisready, i.indislive, i.indisunique, i.indisexclusion,
                        (c.relkind = 'i' AND c.relowner = t.relowner AND i.indrelid = t.oid
                            AND a.amname = 'btree' AND NOT i.indisunique AND NOT i.indisexclusion
                            AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
                            AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
                            AND session_opc.opcnamespace = 'pg_catalog'::regnamespace
                            AND session_opc.opcname = 'uuid_ops'
                            AND timestamp_opc.opcnamespace = 'pg_catalog'::regnamespace
                            AND timestamp_opc.opcname = 'timestamptz_ops'
                            AND pg_get_indexdef(c.oid, 1, false) = '"AgentSessionId"'
                            AND pg_get_indexdef(c.oid, 2, false) = 'COALESCE("Timestamp", "CreatedAt")'
                            AND pg_get_expr(i.indexprs, i.indrelid) = 'COALESCE("Timestamp", "CreatedAt")')
                            IS TRUE AS matches
                    FROM pg_class t
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    JOIN pg_class c ON c.relnamespace = t.relnamespace
                        AND (c.oid IN (SELECT indexrelid FROM pg_index WHERE indrelid = t.oid)
                            OR c.relname = '{{IndexName}}')
                    LEFT JOIN pg_index i ON i.indexrelid = c.oid
                    LEFT JOIN pg_am a ON a.oid = c.relam
                    LEFT JOIN pg_opclass session_opc ON session_opc.oid = i.indclass[0]
                    LEFT JOIN pg_opclass timestamp_opc ON timestamp_opc.oid = i.indclass[1]
                    WHERE t.oid = target_table AND (i.indrelid = t.oid OR c.relname = '{{IndexName}}')
                )
                SELECT * INTO candidate FROM index_identity
                WHERE matches OR relname = '{{IndexName}}'
                ORDER BY (relname = '{{IndexName}}') DESC,
                    (indisvalid AND indisready AND indislive) DESC NULLS LAST, oid
                LIMIT 1;

                IF FOUND THEN
                    IF NOT candidate.matches THEN
                        RAISE EXCEPTION 'Transcript effective-time index % does not match the expected identity (oid=%, kind=%, table=%, owner=%, indisunique=%, indisexclusion=%). See {{Procedure}}.',
                            candidate.relname, candidate.oid, candidate.relkind, candidate.indrelid, candidate.relowner,
                            candidate.indisunique, candidate.indisexclusion
                            USING DETAIL = format('definition=%s', pg_get_indexdef(candidate.oid));
                    END IF;
                    IF NOT (candidate.indisvalid AND candidate.indisready AND candidate.indislive) THEN
                        RAISE EXCEPTION 'Transcript effective-time index % is unusable (oid=%, indisvalid=%, indisready=%, indislive=%). See {{Procedure}}.',
                            candidate.relname, candidate.oid, candidate.indisvalid, candidate.indisready, candidate.indislive;
                    END IF;
                    PERFORM set_config('antiphon.transcript_index_adopted', '1', true);
                    RAISE LOG 'Adopted transcript effective-time index %.% (oid=%).',
                        candidate.nspname, candidate.relname, candidate.oid;
                    RETURN;
                END IF;
                IF EXISTS (
                    SELECT 1 FROM pg_class WHERE relnamespace = table_namespace AND relname = '{{CleanupName}}'
                ) THEN
                    RAISE EXCEPTION 'Legacy transcript index name {{CleanupName}} is occupied. See {{Procedure}}.';
                END IF;
            END
            $adopt$;
            """;

        private static readonly string BuildSql = $$"""
            DO $index$
            DECLARE
                target_table regclass;
                table_namespace oid;
                candidate record;
                total_bytes bigint;
                inline_rows integer;
            BEGIN
                IF current_setting('antiphon.transcript_index_adopted', true) = '1' THEN
                    RETURN;
                END IF;
                LOCK TABLE "TranscriptEntries" IN ACCESS SHARE MODE;
                    target_table := '"TranscriptEntries"'::regclass;
                    SELECT relnamespace INTO table_namespace FROM pg_class WHERE oid = target_table;

                    -- Check without blocking writers. Recheck under the build lock before any scan or DDL.
                    FOR attempt IN 1..2 LOOP
                        WITH index_identity AS (
                            SELECT c.oid, c.relname, n.nspname, c.relkind, c.relowner, i.indrelid,
                                i.indisvalid, i.indisready, i.indislive, i.indisunique, i.indisexclusion,
                                (c.relkind = 'i' AND c.relowner = t.relowner AND i.indrelid = t.oid
                                    AND a.amname = 'btree' AND NOT i.indisunique AND NOT i.indisexclusion
                                    AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
                                    AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
                                    AND session_opc.opcnamespace = 'pg_catalog'::regnamespace
                                    AND session_opc.opcname = 'uuid_ops'
                                    AND timestamp_opc.opcnamespace = 'pg_catalog'::regnamespace
                                    AND timestamp_opc.opcname = 'timestamptz_ops'
                                    AND pg_get_indexdef(c.oid, 1, false) = '"AgentSessionId"'
                                    AND pg_get_indexdef(c.oid, 2, false) = 'COALESCE("Timestamp", "CreatedAt")'
                                    AND pg_get_expr(i.indexprs, i.indrelid) = 'COALESCE("Timestamp", "CreatedAt")')
                                    IS TRUE AS matches
                            FROM pg_class t
                            JOIN pg_namespace n ON n.oid = t.relnamespace
                            JOIN pg_class c ON c.relnamespace = t.relnamespace
                            LEFT JOIN pg_index i ON i.indexrelid = c.oid
                            LEFT JOIN pg_am a ON a.oid = c.relam
                            LEFT JOIN pg_opclass session_opc ON session_opc.oid = i.indclass[0]
                            LEFT JOIN pg_opclass timestamp_opc ON timestamp_opc.oid = i.indclass[1]
                            WHERE t.oid = target_table AND (i.indrelid = t.oid OR c.relname = '{{IndexName}}')
                        )
                        SELECT * INTO candidate FROM index_identity
                        WHERE matches OR relname = '{{IndexName}}'
                        ORDER BY (relname = '{{IndexName}}') DESC,
                            (indisvalid AND indisready AND indislive) DESC NULLS LAST, oid
                        LIMIT 1;

                        IF FOUND THEN
                            IF NOT candidate.matches THEN
                                RAISE EXCEPTION 'Transcript effective-time index % does not match the expected identity (oid=%, kind=%, table=%, owner=%, indisunique=%, indisexclusion=%). See {{Procedure}}.',
                                    candidate.relname, candidate.oid, candidate.relkind, candidate.indrelid, candidate.relowner,
                                    candidate.indisunique, candidate.indisexclusion
                                    USING DETAIL = format('definition=%s', pg_get_indexdef(candidate.oid));
                            END IF;
                            IF NOT (candidate.indisvalid AND candidate.indisready AND candidate.indislive) THEN
                                RAISE EXCEPTION 'Transcript effective-time index % is unusable (oid=%, indisvalid=%, indisready=%, indislive=%). See {{Procedure}}.',
                                    candidate.relname, candidate.oid, candidate.indisvalid, candidate.indisready, candidate.indislive;
                            END IF;
                            RAISE LOG 'Adopted transcript effective-time index %.% (oid=%).',
                                candidate.nspname, candidate.relname, candidate.oid;
                            RETURN;
                        END IF;
                        IF EXISTS (
                            SELECT 1 FROM pg_class WHERE relnamespace = table_namespace AND relname = '{{CleanupName}}'
                        ) THEN
                            RAISE EXCEPTION 'Legacy transcript index name {{CleanupName}} is occupied. See {{Procedure}}.';
                        END IF;

                        total_bytes := pg_total_relation_size(target_table);
                        IF total_bytes >= {{InlineSizeLimitBytes}} THEN
                            RAISE EXCEPTION 'No usable transcript effective-time index found. TranscriptEntries is above the inline size limit (% bytes, must be below {{InlineSizeLimitBytes}}). See {{Procedure}}.',
                                total_bytes;
                        END IF;
                        IF attempt = 1 THEN
                            LOCK TABLE "TranscriptEntries" IN SHARE ROW EXCLUSIVE MODE;
                        END IF;
                    END LOOP;

                    -- A session may lower the row limit to require an operator prebuild.
                    inline_rows := LEAST({{InlineRowLimit}}, GREATEST(0, COALESCE(
                        NULLIF(current_setting('antiphon.transcript_index_inline_rows', true), '')::integer, {{InlineRowLimit}})));
                    IF (SELECT count(*) FROM (SELECT 1 FROM "TranscriptEntries" LIMIT inline_rows + 1) AS bounded)
                        > inline_rows THEN
                        RAISE EXCEPTION 'No usable transcript effective-time index found. TranscriptEntries is above the inline limit (% rows). See {{Procedure}}.',
                            inline_rows;
                    END IF;
                    CREATE INDEX "{{IndexName}}"
                    ON "TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));
                END;
                $index$;
            """;

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LockTimeout);
            migrationBuilder.Sql(StatementTimeout);
            // Keep every index in place. EF rolls back only its history entry.
            migrationBuilder.Sql(ResetTimeouts);
        }
    }
}
