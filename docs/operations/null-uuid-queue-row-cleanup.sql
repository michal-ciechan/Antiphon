-- CARD-2395 D-6. Operator cleanup for null-uuid queue rows that were reinserted on every full
-- snapshot. Do not run this from a migration, Program, the AppHost, Code, Review, or Merge.
--
-- Order: land the writer that records TranscriptNullUuidIdentities, restart the server that
-- persists transcripts, confirm new snapshots no longer add copies, take a backup, then:
--
--   psql -X -v ON_ERROR_STOP=1 \
--     -c "SET antiphon.confirm = 'backup-taken'" \
--     -f docs/operations/null-uuid-queue-row-cleanup.sql
--
-- The script aborts unless that session setting is exactly backup-taken. It aborts when any
-- (AgentSessionId, Kind, Timestamp) among null-uuid QueueEnqueue, QueueDequeue and QueueRemove
-- has more than one md5(Text); a null Text is its own body, distinct from empty. The measured
-- set has one body per triple. The delete keeps the earliest row of each triple, ordered by
-- CreatedAt, then Sequence, then Id. Rows with a uuid, other kinds, and
-- TranscriptNullUuidIdentities are left in place. Leaving the identity rows is what stops the
-- live writer from refilling the copies this script removed.
--
-- docs/investigations/2026-12-26-duplicate-transcript-rows.md has the counts and a variant that
-- works in batches, can be undone without a restore and keeps each session's last row.

\set ON_ERROR_STOP on

BEGIN;

DO $$
BEGIN
    IF current_setting('antiphon.confirm', true) IS DISTINCT FROM 'backup-taken' THEN
        RAISE EXCEPTION 'refusing null-uuid queue cleanup: set antiphon.confirm to backup-taken after a backup';
    END IF;
END $$;

DO $$
DECLARE
    mixed bigint;
BEGIN
    SELECT count(*) INTO mixed
    FROM (
        SELECT 1
        FROM "TranscriptEntries"
        WHERE "Uuid" IS NULL
          AND "Kind" IN ('QueueEnqueue', 'QueueDequeue', 'QueueRemove')
        GROUP BY "AgentSessionId", "Kind", "Timestamp"
        HAVING count(DISTINCT COALESCE(md5("Text"), '<null-text>')) > 1
    ) AS bodies;
    IF mixed > 0 THEN
        RAISE EXCEPTION 'refusing null-uuid queue cleanup: % (AgentSessionId, Kind, Timestamp) groups have more than one md5(Text)', mixed;
    END IF;
END $$;

DELETE FROM "TranscriptEntries" AS doomed
USING (
    SELECT "Id"
    FROM (
        SELECT "Id",
               row_number() OVER (
                   PARTITION BY "AgentSessionId", "Kind", "Timestamp"
                   ORDER BY "CreatedAt", "Sequence", "Id"
               ) AS keep_rank
        FROM "TranscriptEntries"
        WHERE "Uuid" IS NULL
          AND "Kind" IN ('QueueEnqueue', 'QueueDequeue', 'QueueRemove')
    ) AS ranked
    WHERE keep_rank > 1
) AS extra
WHERE doomed."Id" = extra."Id";

COMMIT;
