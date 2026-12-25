# Null-uuid queue rows: stop reinserting them on every full snapshot

Plan task `4cc0cc10` (2026-12-09). The task has no card. The filename uses `card-0000` for that unbound task, the same way `2026-12-09-card-0000-stale-working-probe-bound-plan.md` does.

Investigate `7253659c`. Source base `07f0c93afd9049e6ca3b2c64b962e25c2e56180a` (`origin/master` at plan time). The cited lines were checked on that SHA. Worktree HEAD at plan time was `dd312c44ce235e1d8f63cd79eb69a814c5bd7ff8`, an ancestor of that master. `3adf5f8fcbfc2ce92499f597616107228e5b9d67` is on master and dedupes uuid rows only. `seenSeqs` is still the null-uuid probe.

Runner-defaults revision 2 was read. The global runner is `server2`. The session-runner list returned `desktop` (windows), `server2` (linux) and `server2-temp` (linux). These checkpoints are portable Integration tests. Omit `--runner` and `--platform`.

## Problem

Session `b2f1a869-9bc5-4974-b8ae-53686448fd20` has 3,965,139 transcript rows and stored sequences 1..3,965,186 with 47 gaps. The runner transcript `lastSequence` at measurement was 150,252. Queue kinds are 3,855,717 of the rows, all with a null uuid. Above sequence 3,945,186 the inserts are 14 `(Kind, Timestamp)` identities, 826 copies each, one `md5(Text)` each, event times 2026-11-10 16:48-16:54Z. Copies were still arriving at 20:01Z. The same 7 enqueue timestamps also fill earlier ranges (9,856 rows in sequences 100,000-120,000 and 10,001 rows in 2,000,000-2,020,000).

`IX_TranscriptEntries_AgentSessionId_Sequence` is unique. No sequence value is stored twice. The copies are new sequences, not repeated sequence numbers.

## Ground truth

| What the card assumes | What `07f0c93af` does |
|---|---|
| A full snapshot of the same queue lines is stored once. | Null-uuid rows are skipped only when the runner sequence is already a stored `Sequence` (`AgentSessionRuntime.cs` 1543 and 1561, probe `TranscriptIngestPrelude.cs` 73-78). |
| Rebase keeps that identity. | `storedSeq = e.Sequence > maxSeq ? e.Sequence : maxSeq + 1` (`AgentSessionRuntime.cs` 1566) writes a different sequence. The runner sequence stays missing, so the next snapshot appends another row. |
| Uuid dedup already covers this. | `3adf5f8fc` dedupes `(Uuid, Kind)` only. Queue lines have no uuid (`TranscriptNormalizer.cs` 270-294). |
| The reinsert is every snapshot. | `SyncTranscriptAsync` (`AgentSessionRuntime.cs` 1312-1318, called from `SessionRunnerEventPump.cs` 199-204) and `CatchUpTranscriptAsync` (`AgentSessionRuntime.cs` 980-981 and 1041-1047) persist the full snapshot. |
| CARD-1888 left this alone on purpose. | D-6 kept the sequence probe. The reinsert was recorded as unobserved and filed onward (F-3, answer yes). It is now observed. |
| Cleanup can run as soon as the rows are known. | A delete while this writer is live is refilled. The other plan's probe still walks about 4.0M rows until the duplicates are gone. |

## Decisions

D-1. Only null-uuid `QueueEnqueue`, `QueueDequeue` and `QueueRemove` move off the sequence probe. Any other null-uuid kind keeps today's sequence probe, including the two `ToolResult` rows in `C1403_persist_prelude_is_one_command` and the null-uuid rows in `C1403_persist_prelude_keeps_dedup_and_rebase` and `C1888_duplicates_in_and_across_batches_stay_deduplicated`. A queue row that already has a uuid stays on the uuid probe.

Rejected: content identity for every null-uuid kind. `C1403` stores two null-uuid `ToolResult` rows that share a body and differ by runner sequence. A kind-wide hash would collapse them or would have to include the sequence and then miss a renumbered queue line.

Rejected: mint a synthetic uuid into `TranscriptEntries.Uuid`. `ChannelOutboundTerminalTranscript` and `RecoveryIdentityMatches` still treat a null uuid as a sequence match. The prefix digest in `TranscriptIngestPrefix.Compute` still hashes a null uuid with its runner sequence. Those contracts stay.

D-2. The identity is SHA-256 over the sanitized event, not over the runner sequence. Fields, in order, each with a presence byte so null and empty differ: Kind, the timestamp after `SessionGeneration.Normalize` (the same value the row stores), ParentUuid, Role, Text, ToolName, ToolInput, ToolUseId, ToolIsError, StopReason, ApiCallId, InputTokens, OutputTokens, CacheReadTokens, CacheCreationTokens, ModelCalls, ApiErrorStatus, IsApiError, ApiErrorClass, ApiErrorTimeZoneId, Model. Domain prefix `null-uuid-v1`. Hex, lowercase, 64 characters. Sequence, Uuid and CreatedAt are not inputs.

Rejected: Kind + Timestamp alone. Two different bodies at one timestamp would collapse. The measured 14 identities have one body each, and the hash keeps a second body.

Rejected: a runner-sequence high-water mark. CARD-1888 D-1 already rejected a high-water cut because it can skip an unstored middle entry. A mark also resets when the tailer restarts, which is the 2026-07-23 drop, or it is ignored after restart and the same lines insert again.

D-3. Identities live in a new table `TranscriptNullUuidIdentities`, primary key `(AgentSessionId, Identity)`, no foreign key, no payload, no index besides the primary key. The row is added in the same `SaveChanges` as the transcript row it belongs to. Existing transcript rows are not backfilled and not scanned. The first snapshot after deploy still inserts one more copy of each missing identity, records the key, and then stops. On the hot session that is 14 rows, then no further copies.

Rejected: a partial index on `TranscriptEntries` for `Uuid IS NULL`. Building it walks the 4.74 GB table. A unique index on `(AgentSessionId, Kind, Timestamp)` cannot be created while the duplicates exist.

D-4. For a null-uuid queue row, in order: if that identity is already in the prelude result or already taken in this batch, skip; else if the runner sequence is already in `seenSeqs`, skip and do not write an identity (today's drop, which is how a queue row that was stored at its own sequence stays one row); else rebase with the existing formula and insert the transcript row and the identity row together. Non-queue null-uuid rows still use only `seenSeqs`. Uuid rows are unchanged.

The sequence short-circuit is what avoids a one-time extra copy of every queue row that is already stored at its runner sequence. The measured bug is the other arm: the runner sequence is one of the gaps, `seenSeqs` misses, and the identity is what stops the next snapshot.

Rejected: dropping the sequence short-circuit for queue kinds. The first snapshot would copy every historically correct queue row once.

D-5. The identity probe is another `UNION` branch inside `TranscriptIngestPrelude.ReadAsync`, present only when the batch has at least one null-uuid queue row. The first 512 hashes ride in that command. Further chunks follow the uuid chunk loop. `C1403_persist_prelude_is_one_command` has no queue row, so its SQL shape and its one-command count stay as they are. The new witness asserts one prelude command on its own batch. Tag the command with the existing prelude or identity tag so `QueryBudget` still counts it.

D-6. Cleanup is not a migration and is not run from this card. Code commits `docs/operations/null-uuid-queue-row-cleanup.sql` from the script in this plan and does not execute it. `Database.Migrate()` must not delete transcript rows. The delete waits until the writing server is this build, then a backup, then an operator run. Running it against the old writer refills the table.

## Collision

`docs/superpowers/plans/2026-12-09-card-0000-stale-working-probe-bound-plan.md` is commit `0be3e0089f5ada76880a76e7f681ee8bdc7c78f1` on `feat/card-task-e77398ac` and `feat/card-task-65396259`. That Code edits `AgentSessionRuntime.cs` (the probe), `TranscriptRecoveryRead.cs` and `StaleWorkingTranscriptRecovery.cs`. This card edits `AgentSessionRuntime.cs` only inside `PersistTranscriptCoreAsync` and the individual-row fallback, plus `TranscriptIngestPrelude.cs`. It does not edit the probe, the recovery read, or the watchdog.

Same file, two Code tasks. The orchestrator defers this Code while that Code is in flight, and the later branch rebases after the earlier one lands. This plan does not bound the probe and does not delete the 4.0M rows the probe walks.

## Slices

S1. Add `NullUuidGapReplay_stores_each_queue_identity_once` to `tests/Antiphon.Tests/Application/AgentSessionRuntimeTests.Persist.cs`. The class is already `[Category("Integration")]` and `[Category("Slow")]`. The method uses `PersistFixture` and does not mention the new table. Commit it red. Run CP-1.

Setup, all timestamps fixed at `2026-11-10T16:48:00Z`, not `UtcNow`:

1. Persist two uuid rows at runner sequences 1 and 10 so the stored max is 10 and sequence 5 is a gap.
2. Persist a snapshot of those two rows plus one null-uuid `QueueEnqueue`, runner sequence 5, text `brief`. One queue row is stored, at sequence 11.
3. Persist that same snapshot again. The assertion that fails on `07f0c93af` is: still one `QueueEnqueue`, and `LastStoredSeq` is null.
4. Persist the same payload at runner sequence 6. Still one `QueueEnqueue`.
5. Persist text `other` at the same timestamp and kind. Two `QueueEnqueue` rows.
6. The two uuid rows are still one each. `QueryBudget` sees one prelude command on the replay in step 3.

A passing step 3 on S1 is a stub. A build failure or zero executed tests is not the red.

S2. Production fix, D-1 through D-5, and the cleanup script, D-6. Scaffold the migration with the pinned EF tool through the build slot:

`dotnet tool restore`

`scripts/antiphon build-slot --label migration-scaffold -- dotnet ef migrations add AddTranscriptNullUuidIdentity --project src/Antiphon.Server.Persistence --startup-project server --output-dir ../../server/Migrations`

Keep the generated id, migration, designer and `AppDbContextModelSnapshot.cs` together. The migration creates the new table only. It does not rewrite `TranscriptEntries`. Review the generated `Up` before committing. `Down` drops only that new table. If master has a newer migration id by then, remove the unpublished migration and re-scaffold on the updated base.

Files: `server/Domain/Entities/TranscriptNullUuidIdentity.cs`, `AppDbContext` DbSet and mapping, `TranscriptIngestPrelude.cs`, `AgentSessionRuntime.cs`, the new migration trio, the test method's identity-table count (two identities after step 5), and `docs/operations/null-uuid-queue-row-cleanup.sql`. Do not change `TranscriptIngestPrefix.Compute`. Commit green and run CP-2.

The individual-row fallback clears the change tracker on failure. A queue row that commits there commits its identity in that same save. A `23505` on the transcript row does not leave an identity for a row that was not committed.

## Cleanup script

`docs/operations/null-uuid-queue-row-cleanup.sql` is the operator script. It is not referenced from `Program.cs`, the AppHost, or a migration.

It aborts unless the session setting `antiphon.confirm` is `backup-taken`. The precheck selects null-uuid `QueueEnqueue`, `QueueDequeue` and `QueueRemove` and aborts if any `(AgentSessionId, Kind, Timestamp)` has more than one `md5(Text)`. The measured set passes. The delete keeps the earliest row of each such triple, ordered by `CreatedAt`, then `Sequence`, then `Id`, and deletes the other rows of that triple. It does not touch rows with a uuid, other kinds, or `TranscriptNullUuidIdentities`. Leaving the identity rows in place is what stops a refill after the earliest transcript row is the one that remains.

Order: land this writer, restart the server that persists transcripts, confirm new snapshots no longer add copies, take a backup, set the confirm value, run the script. Do not run it from Code, Review, or Merge.

## Verification design

The brief asked for the checkpoint table in this plan. Code runs it. There is no separate test-design pass.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-nulluuid-red/` | red | `/*/Antiphon.Tests.Application/AgentSessionRuntimeTests/NullUuidGapReplay_stores_each_queue_identity_once*` | D-4 replay | 1 failed, 0 passed | 1 | 10 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-nulluuid-green/` | green | `/*/Antiphon.Tests.Application/AgentSessionRuntimeTests/(NullUuidGapReplay_stores_each_queue_identity_once*)\|(C1403_persist_prelude_is_one_command*)\|(C1403_persist_prelude_keeps_dedup_and_rebase*)\|(C1888_duplicates_in_and_across_batches_stay_deduplicated*)` | D-1, D-4, D-5 | 4 passed, 0 failed | 4 | 15 |

Suffix check at `07f0c93af`: no method starts with `NullUuidGapReplay_stores_each_queue_identity_once`, `C1403_persist_prelude_is_one_command`, `C1403_persist_prelude_keeps_dedup_and_rebase`, or `C1888_duplicates_in_and_across_batches_stay_deduplicated`. `C1403_persist_prelude_is_one_command` is not a prefix of `C1403_persist_prelude_keeps_dedup_and_rebase`.

```text
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-nulluuid-red/ --filter "/*/Antiphon.Tests.Application/AgentSessionRuntimeTests/NullUuidGapReplay_stores_each_queue_identity_once*" --min-executed 1 --results-root .antiphon/nulluuid-checkpoints/red --expected-source-sha <S1 full SHA> --row-timeout 20m --slot-wait-minutes 5
```

CP-2 uses `bin-nulluuid-green/`, the four-method filter, `--min-executed 4`, `--row-timeout 30m`, and the S2 SHA. One build per row. The checkpoint command takes the build slot. Exit 4 means the row did not run.

### Cost

Ordinary Code floor is CP-1 10 plus CP-2 15, 25 minutes, plus authoring. `--expect-about` for Code is that sum plus authoring time. `checkpoints: docs/superpowers/plans/2026-12-09-card-0000-null-uuid-queue-dedupe-plan.md@<full plan commit sha> section "### Checkpoints"`.

## Performance budget

No new duration sample was taken. The build figure is the November Linux census cited by the seat-order plan: `Antiphon.Tests` builds, median 507 seconds, p90 784 seconds, 105 builds, mixed load. Not a p95 of these two methods.

The class is `Integration` and `Slow` and uses `PersistFixture` on the shared `TestDbFixture` Postgres. One schema warm belongs to that fixture. Each test uses its own session id. There is no AppHost, no production runner, and no production database. The new witness seeds fewer than 20 rows. `C1888_duplicates_in_and_across_batches_stay_deduplicated` seeds the existing 1,200-row snapshot. Do not seed millions of rows to imitate session `b2f1a869`.

| Phase | Provisional allowance |
|---|---|
| Slot admission | Outside the row body. Exit 4 means the row did not run. |
| Build | Charged on both rows. About 9 minutes from the census median. CP-2 does not reuse the red output. |
| Fixture | The existing Postgres fixture. No extra container and no migration beyond what that fixture already applies. |
| Body | CP-1 is one failing method. CP-2 is that method plus the two C1403 methods and the 1,200-row C1888 method. |
| Teardown | The fixture's existing dispose. |

EstimatedMinutes is a provisional sample gap, not a measured p95. CP-1's command timeout is 20 minutes and CP-2's is 30 minutes, about twice a 9-minute build plus a short body. The importer's `max(15, 3 * estimate)` deadline is wider than that and is not the R5 budget. No test `[Timeout]` changes. A row whose execution exceeds 30 minutes goes to Debug with the receipt. Record the TRX, phase lines and slot lines under the row's results root.

## Existing tests affected

This adds a table, so the migration and model globs match. `tests/impacted-classes.json` rows expected from the file list:

- `migrations`: `AppDbContextModelTests`, `RunnerDefaultMigrationTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, `WholeMigrationHistoryTests`
- `persistence-model-checks`: `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`

`AgentSessionRuntime.cs` is not one of those globs. Code runs `scripts/antiphon impacted-classes --range <base>..<S2> --json` and reports the rows it actually emits. Those rows stay out of this closed CP list. Merge runs the emitted filters. No public DTO, route, operation label, or remote script changes. The prelude SQL grows only for batches that contain a null-uuid queue row. Uuid-only and non-queue null-uuid batches keep today's command.

## Activation

Activation class: SERVER. The new table is additive and empty. The previous server does not read it and keeps working. `Database.Migrate()` creates the table when the new server starts. The reinsert stops only when the process that runs `PersistTranscriptAsync` is this build. A master land does not restart that process. An rc activation that restarts the server is what picks this up. No runner deploy and no client bundle.

Rollback is the previous server build. The new table can stay. The old writer ignores it and will start copying again.

The cleanup script is not part of activation.

## Out of scope

Bounding or editing the stale-working probe. Deleting the existing copies. Backfilling identities onto old rows. Changing uuid dedupe, the prefix digest, or the sequence probe for non-queue null-uuid rows. A unique constraint on `(AgentSessionId, Kind, Timestamp)`. Filling the 47 sequence gaps.

## Waiting sessions

This plan does not add or change a session that waits for input. With parking disabled there is no automatic release deadline (CARD-1083).
