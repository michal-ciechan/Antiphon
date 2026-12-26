# Data retention removes duplicate queue rows (GitHub #394)

Before CARD-2395 (`bdf56a110d`), every full snapshot replay stored the queue records without a uuid (`QueueEnqueue`, `QueueDequeue`,
`QueueRemove`) again under new sequence numbers. One database had 4.2 million such copies in three ended sessions, about 70% of
`TranscriptEntries`. The fix stopped new copies; the data retention sweep can now remove the old ones on every installation.

**The delete is off by default.** Until `Retention:DuplicateQueueRowDeleteEnabled` is `true`, the pass only searches, counts and logs
the copies it would delete (`Found <n> duplicate queue row(s) in ended session <id>; nothing is deleted while
Retention:DuplicateQueueRowDeleteEnabled is false`), stores that report, and deletes nothing. To switch it on, set the key to `true`
as a database settings override (it applies at the next server restart, like the other `Retention:*` keys), in appsettings, or as
the environment variable `Retention__DuplicateQueueRowDeleteEnabled=true`. The sessions already reported are then cleaned at the next
sweep; the rules below apply once it is on.

- Only sessions that have ended (Stopped or Failed), and only queue rows without a uuid that are identical to an earlier row of the
  session in every stored content column. The first copy stays, and so do the session's last row, every row with a uuid and every row
  a runtime action refers to. `TranscriptNullUuidIdentities` is not touched.
- A session that is still an agent's persistent session is skipped until the agent moves to another session. Resuming it replays its
  history, and a record without an identity whose place became a gap would be stored once more. Use the manual procedure for those.
- The first search that finds copies in a session logs `Found <n> duplicate queue row(s) in ended session <id>; they are deleted
  from <time> on` and deletes nothing. The delete starts at the next sweep, at least nine tenths of `Retention:SweepHours` (default 6)
  after that report.
  There is no side table: for an undo copy, use the manual procedure in `docs/investigations/2026-12-26-duplicate-transcript-rows.md`
  first, or switch the pass off within that time.
- What the pass knows is stored in the new table `TranscriptQueueDuplicateChecks` (one row per ended session it looked at, removed
  with its session): when copies were reported, and up to which sequence a session was found clean. A restart or a second server does
  not report again or delete early, and a clean session is not searched again unless it gets new rows. A session is not marked clean
  while a runtime action names one of its queue rows without a uuid, so a copy held only for now is found later.
- Before each delete the statement checks every condition again, and reads the copy's first row by its key: it must still exist,
  come earlier and have the same content. Each delete batch
  holds the session's state gate and reloads its cached state, so no restart is needed.
- Bounded: `Retention:DuplicateQueueRowBatchSize` rows per batch (5000), `Retention:RowPruneMaxBatchesPerSweep` batches per sweep (50),
  `Retention:DuplicateQueueRowCommandTimeoutSeconds` per statement (300), `Retention:DuplicateQueueRowSessionsPerSweep` sessions
  looked at per sweep (200; reported sessions first). The next sweep continues.
- A session that fails (for example a search past the timeout) is logged with its exception type and the others go on; the pass is
  then recorded as failed in the sweep result.
- Each sweep logs the rows it removed; the sweep summary has `duplicate queue row(s)`.
- Off: `Retention:DuplicateQueueRowDeleteEnabled` = false (the default) stops the delete and keeps the counting;
  `Retention:DuplicateQueueRowSessionsPerSweep` = 0 stops the pass altogether.
- Migration: `20261226171010_AddTranscriptQueueDuplicateChecks` adds the table. It is additive; the previous server ignores it.
