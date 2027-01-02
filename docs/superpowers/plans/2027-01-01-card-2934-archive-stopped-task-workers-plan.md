# CARD-2934 · Archive stopped task workers in place · v2

3,115 of 3,148 agents were stopped workers. Dry run measures eligibility. Archiving reduces list reads without freeing disk.

## Ground truth

| Assumption | Checked at `ef6641006d` and CARD-2932 `6c8d286b9a` |
|---|---|
| Safe to move/delete | 17 incoming FKs cascade (incidents, supervision, reviews), detach (cards, channels) or restrict (recovery). Tasks, sessions, attention and capacity also resolve loose IDs. |
| Stopped proves exit | The dispatcher records Stopped after unconfirmed kills. Seat release also stops parked owners. |
| Searchable deletion history | `seat_latest_owner` protects newest tasks, session retention protects persistent pointers. Older tasks sit inside compressed tree archives. Session pruning logs only totals. |
| Switch shows everything | CARD-2932 separately adds a switch whose on-state uses bare `GET /api/agents`, currently every agent. |

## Decisions

**D-1 · Keep IDs and slugs.** Add nullable UTC `WorkerArchiveMarkedAt` and `WorkerArchivedAt`. Bare GET filters solely on `WorkerArchivedAt IS NULL` before enrichment in `ListSummariesAsync`. Marks stay visible regardless of UpdatedAt. `?includeArchived=true` lifts this filter. Even then, `hideStoppedWorkers=true` excludes stopped pool delegates. Preserve order. Avoid global EF filters to retain detail, joins and transcripts.

| Collection readers checked in scripts/, docs/ and server/Bundles/ | S3 action |
|---|---|
| `AntiphonLogs.cs`, `logs.md` | Keep bare for live transcripts. |
| `AgentTuiProfileSmoke.cs`, `TestDataPrune.cs` | Use includeArchived for name lookup and the board attachment guard respectively. |
| `docs/ops-http.md`, `docs/antiphon-api.md` | Document both filters. Use includeArchived for full lists and name/slug searches. Keep liveSession, working and PowerShell live examples bare. |
| Standing recovery runbook, features 001/002/004/010, plans, specs, investigations | Leave field notes, status probes and historical examples. Full census replays need includeArchived. |
| Bundles | No list GET. Orchestrator cites ops-http and POST. Standing instructions read by ID. |

Keep CARD-2932’s filtered poll and cache keys. The single **Show stopped task workers** switch (`?workers=all`) requests `?includeArchived=true`. Show a small **archived** badge only for non-null `workerArchivedAt`.

**D-2 · Pool.** Skip archived workers in both warm picks, janitor and pinned dispatch. Refuse archived ID pins. Route `--on-agent` and API follow-ups through the retired-owner path (inherited context or frozen tip). Direct starts and racing revivals clear both stamps in the same status UPDATE, even if EF loaded nulls.

**D-3 · Require 60 quiet days** since the latest agent update, task completion or session activity/end. Require Stopped and `PoolDelegateRelease.CanRelease` (pool delegate without AlwaysOn, board or specialist ties). Exclude warm/reserved workers, card assignments, standing links, channels, schedules, active pins and recovery.

- Match tasks by agent and session, including parks and children. Require terminal completion and a task matching the persistent session. Hold Blocked, pending questions/input, resumable sessions, unresolved kills and release debt. Require unambiguous Stopped/Failed sessions with exit code, signal or runner proof.
- Require ReadOnly, completed retirement or Landed/AlreadyPresent with cleanup for the attempt. Hold unproved Shared work, pending lands, dirty/unknown mirrors, remote residue, unreleased slots, sync debt and unpublished-work incidents. No Git or runner probes.
- **Retention counts as ended.** Upsert `WorkerTaskEnds` (TaskId key, AgentId, SessionId, completion, work clearance) inside task deletion. Stamp matching rows with the session’s last activity in its prune transaction. These facts survive archive expiry even with worker archiving Off. Backfill once in bounded batches from verified archives. Live/restored rows win. Missing rows without exact deletion evidence keep the worker visible.

**D-4 · WorkerArchive** runs before TaskMarks at startup and every six hours. Ship `Retention:WorkerArchiveMode=Off`. Operator runs **DryRun** first (count eligible, held by reason, marked and due without writes), then **Execute**. One eligibility query per sweep marks, clears invalid marks or archives still-eligible workers after **7 days of review**. Dispatch and replies can intervene. Change up to `Retention:WorkerArchiveBatchSize` (positive, default 200) atomically in ID order, skipping locked rows. Preserve UpdatedAt. Only Off disables this pass. Marks keep aging.

If all 3,115 qualify without contention, 16 batches span 15 × 6 hours. Each archives seven days later. Total **10 days 18 hours** from first mark, plus up to six hours to start.

Operator-only `POST /api/operator/worker-archive/{id}/restore` previews unless `?execute=true`. Clear both stamps and advance UpdatedAt once for a fresh window. No launch. Task restore alone leaves visibility unchanged.

## Known issues

An unrelated pin can commit after the sweep snapshot. Its ID still resolves. Restore explicitly. Legacy session deletes without receipts cannot be inferred from age.

## Slices in landing order

1. **S1 · V-1** Agent.cs, WorkerTaskEnd.cs, AppDbContext.cs, additive server/Migrations, TaskReferenceInventory.cs (tolerates missing), DataRetentionStore{,.TaskDelete,.TaskRestore}.cs. Test predecessor, rollback, backfill, prune and restore.
2. **S2 · V-2** AgentTaskDispatcher{,Store.Queries,PartialsStore}.cs, AgentTaskService.cs and AppDbContext.cs. Test D-2 including concurrent start.
3. **S3 · V-3** After CARD-2932 lands, ship D-1 scripts and guides with AgentEndpoints.cs, AgentDtos.cs, AgentService.cs, IAgentStore.cs, AgentStore.cs, TaskRetentionEndpoints.cs, agents.ts, AgentsPage.tsx and BYOA hints (pageContexts.ts, ByoaGuides.cs). Test flag combinations, detail, restore authorization/preview/idempotence, script queries (smoke fake drops query strings) and switch/badge.
4. **S4 · V-4** RetentionSettings.cs, appsettings.json, DataRetentionService.cs, IDataRetentionStore.cs, DataRetentionStore.Workers.cs and docs/task-retention.md. Test holds, deadlines, modes, review interruption and batch progress. **R-1** Update exact pass order.

**Existing tests affected** · CP-4–7 and CP-9 below. See [CARD-1782](../../../tests/impacted-classes.json) migrations, persistence-model-checks, contracts, layering-guard and statement-budgets (C1149_C1150). Preserve dispatch query counts. No operation label or remote script changes.

### Checkpoints

Any OS. Integration except script units and Vitest. Commit red then green. No skips.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.Migrations.Tests | schema | `/*/*/WorkerArchiveMigrationTests/*` | V-1 | pass | 1 | 2 | 4 | true |
| CP-2 | S1 | tests/Antiphon.Server.DataRetention.Tests | proof | `/*/*/WorkerArchiveEvidenceTests/*` | V-1 | pass | 4 | 3 | 6 | true |
| CP-3 | S2 | tests/Antiphon.Server.DispatchPipeline.Tests | pool | `/*/*/WorkerArchivePoolTests/*` | V-2 | pass | 4 | 3 | 6 | true |
| CP-9 | S1 | CP-2 | order | `/*/*/DataRetentionServiceTests/C1654_FailingPassLeavesLaterPassesRunning` | R-1 | pass | 1 | 1 | 2 | true |

## Later slices

The S1 backfill runs before Sessions. CP-9 checks this order now and must also check WorkerArchive before TaskMarks in S4. Move the following rows into the checkpoint table with their test classes.

- CP-4 | S3 | tests/Antiphon.Tests | list | `/*/*/AgentListStoppedWorkersTests/*` | V-3 | pass | 4 | 4 | 8 | true
- CP-5 | S3 | tests/Antiphon.Tests.Tui | smoke | `/*/*/AgentTuiSmokeScriptTests/*` | V-3 | pass | 18 | 2 | 4 | true
- CP-6 | S3 | tests/Antiphon.Tests.Scripts | prune | `/*/*/TestDataPruneCommandTests/*` | V-3 | pass | 5 | 2 | 4 | true
- CP-7 | S3 | n/a | client | `scripts/antiphon test-client src/features/agents/AgentsPage.test.tsx` | V-3 | gates clean, 36 pass | n/a | 3 | 6 | true
- CP-8 | S4 | tests/Antiphon.Server.DataRetention.Tests | sweep | `/*/*/WorkerArchiveSweepTests/*` | V-4 | pass | 7 | 3 | 6 | true

## Performance budget

Provisional CARD-2934 estimates including builds, 23 min green. No Plan builds or measured p95. Share PostgreSQL (15 s start, 10 ready), migrations (15), seed (5) and isolated host (10) per assembly. Only CP-1 upgrades a predecessor. Per test allow 2 s clone, 5 body, 1 teardown. Fake TimeProvider, zero child starts per test on either OS. Compare list bytes, SQL count and latency on 3,148 rows. Keep TRX, client log and phase spans with checkpoint receipts. Separate DB/HTTP, wall, build and slot wait. Record SHA, host, OS and load for five ordinary runs and tune timeouts to ~2× measured p95. Debug any run, batch or row over 30 min.
