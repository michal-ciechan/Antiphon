# Duplicate queue rows in three transcripts: how to remove them

State: done in production on 2026-12-26, approved by the operator, with the server running. The sections below the result are the proposal as it was written before.

## Result

- All 4,223,592 listed rows are in `transcript_duplicate_rows` and no longer in `TranscriptEntries`. Every moved row still has an earlier row with the same session, kind, time and text. The three sessions keep 156,539 rows, and their last sequence numbers are unchanged.
- `TranscriptEntries` has about 1.73 million rows. It still takes 3.27 GB plus 1.39 GB of indexes; the empty space is reused, so a `VACUUM FULL` is not worth its lock.
- The server did not have to stop. The three sessions had ended, and the script keeps the last row of each, so new sequence numbers stay right. This holds for these rows only; other outside changes to transcripts still need a restart.
- The batches of 50,000 rows below are too large for the production disk: even 1,000 rows could pass 8 seconds while the pages were cold. What worked: 250 to 2,000 rows by measured time, a pause of at least one second, and waiting while the host's load is above 30, a `pg_dump` runs, or two other queries run longer than 5 seconds.
- Agent starts failed for a time while the first batches and a backup ran beside the slow brief search. Do not run this next to a backup or a rollout.
- `transcript_duplicate_rows` (2.3 GB) and `transcript_duplicate_ids` (0.4 GB) still exist. Dropping them is the operator's decision, after a few days.

Other deployments: GitHub #394.

Update (GitHub #394): the data retention sweep can remove these copies by itself, from ended sessions, in bounded batches (pass
`DuplicateQueueRows`, settings `Retention:DuplicateQueueRow*`). It ships counting only: nothing is deleted until
`Retention:DuplicateQueueRowDeleteEnabled` is set to `true`. The first search that finds copies in a session only logs their number;
the sweep after one `Retention:SweepHours` deletes them for good. A session that is still an agent's persistent session is skipped. Use
the procedure below for those, to remove copies sooner, or to keep the removed rows for an undo. The pass never touches the procedure's
helper tables.

## What is there

Until CARD-2395, a snapshot replay stored queue records without a uuid (`QueueEnqueue`, `QueueRemove`, `QueueDequeue`) again under new sequence numbers. Three ended sessions hold almost all of it:

| Session | Rows | Queue rows without uuid | Different records | Rows the procedure would move |
|---|---|---|---|---|
| `b2f1a869-9bc5-4974-b8ae-53686448fd20` | 3,965,408 | 3,855,829 | 10,680 | 3,845,148 |
| `0b70a773-d281-4449-b975-1a1b8a081a97` | about 302,650 | 286,198 | 252 | 285,945 |
| `08a89212-d040-4659-b166-94746c8df0eb` | about 112,136 | 92,558 | 58 | 92,499 |

In the first session, 14 records from 10 November 16:48 to 16:54 make up 99.7% of the queue rows, with 274,651 copies each or slightly more. Together the three sessions hold 4,223,592 removable rows, about 70% of the table.

It does not happen any more. The fix (`bdf56a110d`) stores one identity per record. The last 14 copies in the first session arrived on 16 December 09:26 together with its 14 identities, which is the one extra copy the fix allows for a record stored before it. Since 17 December none of the other 327 sessions with identities has more such rows than identities.
No other kind of row without a uuid exists in the table.

## Is it worth doing

It is not urgent. The session seed no longer reads these rows. Removing them helps the other statements that count or scan a whole session, and backups. The table keeps its size on disk: the space becomes reusable, and only `VACUUM FULL` would return it, under a lock that stops all transcript reads and writes.

## Procedure

[null-uuid-queue-row-cleanup.sql](../operations/null-uuid-queue-row-cleanup.sql) already exists for this. It covers every session, but it deletes everything in one transaction, can be undone only from a backup, and can delete a session's last row, so that later rows reuse its sequence number. The script below avoids these three points.

Stop the server first: it caches session state, and an outside change to transcripts needs a restart (see [session runtime invariants](../session-runtime-invariants.md)). Take the usual snapshot. Run the script once per session with `psql -v ON_ERROR_STOP=1`; rename the two helper tables between sessions.

Each batch is one statement that deletes rows and stores the same rows in a side table, so a row is always in exactly one place and a stop between batches is harmless. The script keeps the first copy of every record, everything with a uuid, the session's last row (so new rows never reuse a sequence number) and any row a runtime action refers to.

```sql
\set session '''b2f1a869-9bc5-4974-b8ae-53686448fd20'''
CREATE TABLE transcript_duplicate_ids AS
SELECT "Id", row_number() OVER (ORDER BY "Sequence") AS n FROM (
  SELECT t."Id", t."Sequence", row_number() OVER (
      PARTITION BY t."Kind", t."Timestamp", t."ParentUuid", t."Role", t."Text", t."ToolName", t."ToolInput", t."ToolUseId",
        t."ToolIsError", t."StopReason", t."ApiCallId", t."InputTokens", t."OutputTokens", t."CacheReadTokens",
        t."CacheCreationTokens", t."ModelCalls", t."ApiErrorStatus", t."IsApiError", t."ApiErrorClass", t."ApiErrorTimeZoneId", t."Model"
      ORDER BY t."Sequence") AS copy
  FROM "TranscriptEntries" t
  WHERE t."AgentSessionId" = :session AND t."Uuid" IS NULL AND t."Kind" IN ('QueueEnqueue', 'QueueDequeue', 'QueueRemove')) d
WHERE copy > 1
  AND "Sequence" < (SELECT max("Sequence") FROM "TranscriptEntries" WHERE "AgentSessionId" = :session)
  AND NOT EXISTS (SELECT 1 FROM "SessionRuntimeActions" a WHERE a."TranscriptEntryId" = d."Id");
ALTER TABLE transcript_duplicate_ids ADD PRIMARY KEY (n);
ANALYZE transcript_duplicate_ids;
-- Compare with the table above. Stop here if it differs.
SELECT count(*) AS to_move FROM transcript_duplicate_ids;

CREATE TABLE transcript_duplicate_rows (LIKE "TranscriptEntries" INCLUDING DEFAULTS);
SELECT format('WITH moved AS (DELETE FROM "TranscriptEntries" t USING transcript_duplicate_ids d WHERE t."Id" = d."Id" AND d.n > %s AND d.n <= %s RETURNING t.*) INSERT INTO transcript_duplicate_rows SELECT * FROM moved', b, b + 50000)
FROM generate_series(0, (SELECT count(*) FROM transcript_duplicate_ids), 50000) b
\gexec
SELECT count(*) AS moved FROM transcript_duplicate_rows;
VACUUM (ANALYZE) "TranscriptEntries";
```

Undo, at any time while the side table exists:

```sql
INSERT INTO "TranscriptEntries" SELECT * FROM transcript_duplicate_rows;
```

Drop the two helper tables only after a few days without a complaint, and only by the operator's decision.

## Test

Tried twice on a local Postgres 16 with the production columns and indexes, 3,965,408 rows of the same shape in one session and 1.9 million rows in others. It moved 3.84 million rows in 97 s and in 35 s, including the `VACUUM`. After the undo, the row count and a hash over every row were the same as before. The three `c1915` triggers were not part of the test: the delete trigger only updates `SessionTranscriptSummaries`, which is empty in production. Expect production to take longer than the laptop.

## A plain VACUUM (ANALYZE)

It is safe but no longer needed for the seed. It takes a lock that blocks neither reads nor writes, only other maintenance and schema changes on the table. It has to read the 101,717 of 375,671 pages that are not marked all-visible (about 800 MB) and has almost nothing to remove (5,825 dead rows). Afterwards index-only scans no longer visit the table: counting the first session made 1,761,210 such visits. The statements that count a whole session during ingest would profit.

It is also about to happen by itself. Autovacuum starts after 1,105,736 inserts; the table was at 1,087,373.
