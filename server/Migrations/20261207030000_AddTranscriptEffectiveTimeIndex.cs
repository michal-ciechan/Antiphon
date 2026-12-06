using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    public partial class AddTranscriptEffectiveTimeIndex : Migration
    {
        private const string IndexName = "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp";
        private const string CleanupName = IndexName + "_invalid";

        private const string Catalog = $$"""
            SELECT c.relname, i.indisvalid,
                i.indisvalid AND i.indisready AND i.indislive AS usable,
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
                    AND pg_get_expr(i.indexprs, i.indrelid) = 'COALESCE("Timestamp", "CreatedAt")') IS TRUE AS matches
            FROM pg_class c
            JOIN pg_class t ON t.oid = '"TranscriptEntries"'::regclass
            LEFT JOIN pg_index i ON i.indexrelid = c.oid
            LEFT JOIN pg_am a ON a.oid = c.relam
            LEFT JOIN pg_opclass session_opc ON session_opc.oid = i.indclass[0]
            LEFT JOIN pg_opclass timestamp_opc ON timestamp_opc.oid = i.indclass[1]
            WHERE c.oid IN (to_regclass('"{{IndexName}}"'), to_regclass('"{{CleanupName}}"'))
            """;

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // CARD-0698/CARD-1773: commit the rename before executing standalone concurrent DDL.
            // The cleanup name can survive a cancelled DROP. CREATE can leave the canonical name invalid.
            migrationBuilder.Sql($$"""
                DO $index$
                DECLARE
                    candidate record;
                    quarantine boolean := false;
                    cleanup_present boolean := false;
                BEGIN
                    FOR candidate IN {{Catalog}} LOOP
                        IF NOT candidate.matches OR (candidate.indisvalid AND NOT candidate.usable) THEN
                            RAISE EXCEPTION 'Unexpected relation at transcript effective-time index name: %', candidate.relname;
                        END IF;
                        IF candidate.relname = '{{CleanupName}}' THEN
                            IF candidate.indisvalid THEN
                                RAISE EXCEPTION 'Valid index at transcript effective-time cleanup name: %', candidate.relname;
                            END IF;
                            cleanup_present := true;
                        ELSE
                            quarantine := NOT candidate.indisvalid;
                        END IF;
                    END LOOP;
                    IF quarantine THEN
                        IF cleanup_present THEN
                            RAISE EXCEPTION 'Both transcript effective-time index names contain invalid indexes';
                        END IF;
                        ALTER INDEX "{{IndexName}}" RENAME TO "{{CleanupName}}";
                    END IF;
                END;
                $index$;
                """);

            migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{CleanupName}";""", suppressTransaction: true);
            migrationBuilder.Sql($$"""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "{{IndexName}}"
                ON "TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));
                """, suppressTransaction: true);

            // IF NOT EXISTS checks the name only. Qualify the result before writing migration history.
            migrationBuilder.Sql($$"""
                DO $index$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM ({{Catalog}}) indexes
                        WHERE relname = '{{IndexName}}' AND matches AND usable
                    ) OR to_regclass('"{{CleanupName}}"') IS NOT NULL THEN
                        RAISE EXCEPTION 'Transcript effective-time index is not valid and ready with the expected definition';
                    END IF;
                END;
                $index$;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($$"""
                DO $index$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM ({{Catalog}}) indexes
                        WHERE relname = '{{IndexName}}' AND NOT matches
                    ) THEN
                        RAISE EXCEPTION 'Unexpected relation at transcript effective-time index name: {{IndexName}}';
                    END IF;
                END;
                $index$;
                """);
            migrationBuilder.Sql($"""DROP INDEX CONCURRENTLY IF EXISTS "{IndexName}";""", suppressTransaction: true);
        }
    }
}
