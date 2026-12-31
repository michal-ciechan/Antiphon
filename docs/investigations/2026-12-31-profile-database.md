# Production database profile, 2026-12-31

Read-only profile of the production PostgreSQL 16.14 cluster in `antiphon-server2-postgres-postgres-1` on server2. Every session set `default_transaction_read_only=on`, `statement_timeout=30s`, `lock_timeout=1s`. No setting was changed, nothing was restarted, and `EXPLAIN` was never run with `ANALYZE`.

The five costs below are ranked by execution time added between the statement dumps at 2026-12-31 08:28:58.637Z and 08:42:55.984Z (837s). That dump has 788 statements whose time increased, summing 241,098 ms, which is 0.29 of one core. The same statements were still moving at 08:46:14.481Z (198s later). Database counters were also read at 08:12:22.496Z, 08:27:44.186Z and 08:42:54.728Z. `pg_stat_statements` was last reset at 2026-11-28 10:24:57Z (`dealloc` 8). Those 33-day totals are quoted so this half hour is not treated as the lifetime, and the lifetime leaders that did not run are listed after the five.

Code cited is `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`.

## Five biggest costs

### 1. Delivered-spill queue load returns no rows

Measured: queryid `-2185871777125623649`, 1,510 calls, +31,391 ms, mean 20.79 ms, 0 rows, 0 `shared_blks_read`. In the next 198s it added 613 calls. Lifetime since 28 Nov: 674,647 calls, 2,969,236 ms, mean 4.40 ms, 0 rows, 736,160,006 buffer hits (1,091 per call).

Shape: `SELECT` every column of `SessionQueuedMessages` `WHERE AgentSessionId=$1 AND Status=$2 AND DeliveryVerdict=$3 AND RemoteSpillBody IS NOT NULL AND DeliveryAttempts>$4`.

Where: `QueueAttention.DeliveredSpillAwaitingReceipt` (`server/Application/Services/QueueAttention.cs:47-51`), loaded by `ListTrackedForSessionAsync` (`server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs:300-306`) from `ReconcileDeliveredSpillsLockedAsync` (`server/Application/Services/SessionMessageQueueService.cs:3789-3790`). The existing index is `(AgentSessionId, Status, Sequence)` (`server/Infrastructure/Data/AppDbContext.cs:2026-2027`). The select list includes `Body` and `RemoteSpillBody`, both `text`.

Smallest repair: probe that predicate with an index that matches it, and do not read `Body` until a row matches.

Expected gain: the 31s per 14 minutes measured here. The lifetime mean is 4.4 ms, so the recent calls are slower than the 33-day average; the gain is the scan, not a promise about the older 4.4 ms calls.

Risk: a partial index that drifts from `DeliveredSpillAwaitingReceipt` skips a spill that still needs a receipt.

### 2. Interrupted-sent queue load returns no rows

Measured: queryid `4898062500333244076`, 944 calls, +23,930 ms, mean 25.35 ms, 0 rows, 0 `shared_blks_read`. In the next 198s it added 79 calls (slower than the 14-minute rate, still present). Lifetime: 431,455 calls, 1,774,574 ms, mean 4.11 ms, 1 row in total.

Shape: the same full-column `SessionQueuedMessages` select `WHERE AgentSessionId=$1 AND Status=$4 AND DeliveryVerdict IS NULL AND LastDeliveryStartedAt IS NOT NULL AND LastDeliveryStartedAt<=$2 AND LastDeliveryStartedAt>=$3 ORDER BY Sequence`.

Where: `QueueAttention.InterruptedSent` (`server/Application/Services/QueueAttention.cs:59-65`), same `ListTrackedForSessionAsync`, from `LoadInterruptedSentRunAsync` (`server/Application/Services/SessionMessageQueueService.cs:4366-4375`).

Smallest repair: same as the spill load. A partial index can cover status, a null verdict and `LastDeliveryStartedAt IS NOT NULL`; the time window stays a residual filter.

Expected gain: the 24s per 14 minutes measured here.

Risk: the age window is the safety bound on re-pressing Enter. Dropping it would recover attempts the code deliberately leaves alone.

### 3. Released-seat scan returns no rows

Measured: queryid `-2788275463497500607`, 98 calls, +14,365 ms, mean 146.58 ms, 0 rows, 0 `shared_blks_read`. In the next 198s it added 19 calls (about one every 10s, same cadence). Lifetime: 243,249 calls, 31,762,234 ms, mean 130.58 ms, 0 rows, 75,010,753 `shared_blks_read`.

Shape: `SELECT Id FROM AgentTasks WHERE ReleasedSeatAnswerId IS NOT NULL AND ReleasedSeatAnswer IS NOT NULL ORDER BY ReleasedSeatAnswerAcceptedAt, Id`.

Where: `ListReleasedSeatAnswerTaskIdsAsync` (`server/Infrastructure/Data/AgentTaskDispatcherStore.Queries.cs:785-789`), called from `RecoverReleasedSeatAnswersAsync` (`server/Application/Services/AgentTaskDispatcher.cs:5819`) on the maintenance tick (`AgentTaskDispatcher.cs:449`). `EXPLAIN` (no `ANALYZE`) is a sequential scan, planner cost 7621, estimated 1 row. No index mentions `ReleasedSeat`. `AgentTasks` heap at 08:12 was 58,318,848 bytes (50,267 live rows).

Smallest repair: a partial index on `(ReleasedSeatAnswerAcceptedAt, Id)` with both columns `IS NOT NULL`.

Expected gain: the 14s per 14 minutes, and the sequential scan. This window added no buffer misses, so the gain is CPU, not disk.

Risk: the partial predicate has to match both `NOT NULL` checks or the tick stops seeing an accepted answer.

The same cadence also ran three smaller `AgentTasks` reads, 98 calls each, 0 new buffer misses: tasks by `AgentId` projecting six columns (+5,164 ms, `FailedTaskSessionOwnershipStore.cs:13-15`), the pool-release projection (+4,621 ms, `AgentTaskDispatcherStore.Queries.cs:1009-1017`), and a full `AgentTasks` row load `WHERE AgentId = ANY ($1) ORDER BY CreatedAt DESC` (+4,994 ms, 819 rows). That full-row load was not pinned to one method.

### 4. Task short-id lookup casts Id to text

Measured: queryid `8083665458927411775`, 147 calls, +14,196 ms, mean 96.57 ms, 147 rows, 0 `shared_blks_read`. In the next 198s it added 17 calls. Lifetime: 224,716 calls, 15,607,528 ms, mean 69.45 ms, 1,377,212,277 buffer hits (6,129 per call). The heap is 7,120 blocks, so a typical call touches about 86% of it.

Shape: `SELECT Id FROM AgentTasks WHERE Id::text LIKE $1 LIMIT $2`.

Where: `ResolveTaskIdAsync` (`server/Infrastructure/Data/AgentTaskStore.cs:380-384`), used for an 8-hex short id (`AgentTaskService.cs:4575-4576`). `EXPLAIN` (no `ANALYZE`) of `Id::text LIKE '00000000%' LIMIT 2` is a sequential scan, planner cost 7994, estimated 249 rows before the limit.

Smallest repair: an expression index on the 8-character text prefix, or a stored prefix, so the lookup is not a cast-and-scan.

Expected gain: the 14s per 14 minutes and most of the heap visit per lookup.

Risk: `Guid.ToString()` is the dashed form. A prefix index has to match that text, not a uuid range.

### 5. Workspace-slot owed load reads the task heap and toast

Measured: queryid `6123246052552756424`, 13 calls, +9,404 ms, mean 723.38 ms, 46 rows, +429,767 `shared_blks_read` (3.28 GiB). That is the only material new buffer-miss source in the 837s window (33,059 blocks per call). In the next 198s it added 2 calls. Lifetime: 189 calls, 131,880 ms, mean 697.8 ms, 768 rows, 6,391,877 `shared_blks_read` (33,819 blocks per call). `AgentTasks` heap plus toast at 08:12 was 58,318,848 + 208,224,256 bytes, 32,538 blocks.

Shape: the full `AgentTasks` column list, lateral joins to `AgentTaskEvents` and `TaskWorktreeMirrorBindings` on the slot-generation text, `ORDER BY CompletedAt LIMIT $1`.

Where: `WorkspaceSlotReleaseStore.Owed` (`server/Infrastructure/Data/WorkspaceSlotReleaseStore.cs:16-61`) and `ListOwedAsync` (`WorkspaceSlotReleaseStore.cs:75-80`), called from `WorkspaceSlotReleaseService.ReconcileAsync` (`server/Application/Services/WorkspaceSlotReleaseService.cs:55`). `Take(50)` is the limit parameter. The releaser then uses the entity (`WorkspaceSlotReleaseService.cs:57-69`).

Smallest repair: index the owed filter (`RemoteWorkspaceSlotId IS NOT NULL AND RemoteWorkspaceSlotReleasedAt IS NULL`) and do not detoast the large text columns in the list.

Expected gain: the 9.4s and the 3.28 GiB of buffer misses per 14 minutes. Container block read in a neighbouring 15 minutes was 5.7 MB (below), so this miss stream is cache traffic, and the measured cost is CPU time.

Risk: `ReconcileAsync` reads several fields off the entity before it releases. A projection that drops one of those fields changes the release decision.

## What that half hour did not spend

These are the largest `pg_stat_statements` totals since 2026-11-28 10:24:57Z. Call counts did not move between 08:12 and 08:46, except `prompt-span.read`, which added 4 calls and 18 ms. They are not the current rate. `pg_stat_statements` total time at 08:12 was 2,248,315,284 ms across 4,749 statements.

1. `-- session-state.seed`, queryid `-5883336755702543736`: 39,449 calls, 362,996,266 ms (16.1% of statement time), mean 9,201.7 ms, max 195,679.6 ms, 24,182,428,704 `shared_blks_read` (38.4% of statement reads, 4.69 GiB per call). A second seed id `-6625859212254638847` has 13,553 calls, 27,320,332 ms, mean 2,015.8 ms. Source: `SessionStateLoader.Sql`, executed at `server/Infrastructure/Data/SessionStateLoader.cs:111`. The activity lateral (`SessionStateLoader.cs:83-89`) is `count`, `count FILTER (Timestamp IS NULL)` and `max(Timestamp)` over the activity predicate, with no `LIMIT`. The count lateral is capped at 100,000 (`SessionStateLoader.cs:45`, `60-64`). `EXPLAIN` (no `ANALYZE`) of that activity aggregate on the nil session is a bitmap heap scan plus the text filter, planner cost 681; that cost is the empty-session estimate, not the 4.69 GiB production call. The capped count is an index-only scan, cost 65. The end lookup is an index-only backward scan, cost 1.44. Smallest repair: stop the activity lateral reading every `Text` after the end. Expected gain is bounded by the 363e6 ms and 24e9 blocks, and this window's delta was 0. Risk: `HasActivity`, `HasNullTimestampActivity` and `max(Timestamp)` are aggregates, not existence.

2. `AgentTaskEvents` load scan, queryid `-845437680624024013`: 487,670 calls, 282,626,787 ms, mean 579.5 ms. `IX_AgentTaskEvents_LoadObservation` stayed at 487,750 scans. `IX_AgentTaskEvents_LoadObservationPending` added 182 scans and 58 tuples in the second 15 minutes. The pending index is the one the current source uses (`server/Infrastructure/Data/HostLoadModel.cs:59-64`). No further repair.

3. Unscoped transcript `LIKE`, queryid `-7689661953523830361`: 21,968 calls, 172,926,644 ms, mean 7,871.8 ms, 8,015,392,661 `shared_blks_read`. Stored predicate: `Text IS NOT NULL AND Text LIKE $1 AND Kind IN ($2, $3)`, with `AgentSessionId` only in the select list. `EXPLAIN` (no `ANALYZE`) is a parallel sequential scan, planner cost 432,746. Current source `ListBriefPromptsAsync` filters `AgentSessionId` (`server/Infrastructure/Data/SessionMessageQueueStore.Parts.cs:184-191`), called from `SessionMessageQueueService.DispatchBrief.cs:97`. The running statements did not send the unscoped shape during this window. Whether a burst outside the window still sends it was not measured.

4. `-- prompt-span.read`, queryid `7745133647537582187`: 179,739 calls by 08:12, 89,085,783 ms, mean 495.6 ms. This window added 4 calls and 17.9 ms. Source when `after` is null: `server/Infrastructure/Data/TranscriptPromptSpanStore.cs:32-42`, callers `server/Application/Services/TranscriptPromptSpan.cs:134`, `143`, `193`.

5. Untagged `SessionQueuedMessages` `EXISTS`, queryid `-7858652578982546243`: 4,592,395 calls, 93,471,438 ms, mean 20.35 ms. Frozen. The tagged form `-- rt.check.completion-note` (queryid `7832192235279995732`) added about 5,400 calls per 15 minutes at 0.08 ms each, while its lifetime mean is still 9.99 ms over 3,295,876 calls. The tagged statement is `HasCompletionNoteAsync` (`server/Infrastructure/Data/AgentTaskCheckStore.cs:64-88`). The frozen 20 ms shape was not pinned to a second method.

`-- session-state.pins` did run: 14 calls, +4,602 ms, mean 329 ms, 13,865 rows, 0 buffer misses (`SessionStateLoader.cs:125-130`). That is smaller than the five.

## What is fine

Counters below are the `antiphon` database. Interval A is 08:12:22.496Z to 08:27:44.186Z (921.7s). Interval B is 08:27:44.186Z to 08:42:54.728Z (910.5s).

- Commits: +150,995 then +139,080 (164/s then 153/s). Rollbacks stayed a small fraction of that.
- Buffer misses: +556,270 then +508,366 blocks (4.7 then 4.6 MB/s). Buffer hits: 279 then 272 MB/s. Lifetime hit ratio at 08:12 was 86.03% (`blks_hit` 411,992,493,209, `blks_read` 66,884,712,064). `track_io_timing` is off, so those misses are not disk time.
- Container block device 8:0, from the cgroup at 08:27:56Z and 08:42:52Z (896s): read +5.69 MB (6.3 KB/s), write +260.4 MB (289 KB/s). Lifetime container read was 77.5 GB against 66.9 billion buffer misses, so most historical misses were not container block reads either. Host disk writes in the same period were gigabytes, against 38.2 MB then 46.1 MB of WAL. The host disk is the other workloads, not this database.
- WAL: +38.2 MB then +46.1 MB. Checkpoints: +3 timed and +0 requested in each interval (`checkpoint_timeout` 300s). `checkpoints_req` is still 1 since 28 Nov.
- Backends: 19, then 14, then 16, of `max_connections` 100. Lock waiters: 0 at the second and third samples. One connection was active, and it was the profiling session.
- Temp files: +24 files / 296 MB, then +19 files / 253 MB. The eight largest lifetime `temp_blks_written` statements are all `-- rt.diag.pgss`. This window's temp bytes were not attributed to a queryid (the dumps did not include `temp_blks`).
- Autovacuum is working. `TranscriptEntries` dead 0.69%, last autovacuum 2026-12-26, last autoanalyze 2026-12-29. `AgentTaskEvents` dead 0.89% with one autovacuum on 2026-12-09, under the default scale factor. `AgentTaskLandNotifications` autovacuum count 559, last 08:00:54Z. `SessionRuntimeActions` is vacuumed continuously (26,356 autovacuums, a 3-row table). No vacuum was running at 08:12.
- No duplicate index definitions (`INDEX_DUPES` returned 0 rows). 743 indexes were listed. Many show zero scans since 28 Nov, including unique indexes that exist to enforce a constraint. That is not a measured time cost this morning.
- `TranscriptEntries` sequential scans stayed at 354,342 across both intervals (1,904,649 live rows at 08:12, heap 3.43 GB, toast 532 MB). Its index scans rose by 38,442 then 32,613.
- High-frequency statements stayed cheap. The wide `AgentSessions` select added 12,773 calls at 0.05 ms. `BEGIN` added 5,486 calls at 0.01 ms. `SELECT Status, CompletedAt FROM AgentTasks WHERE Id=$1` added 8,834 calls at 0.03 ms.
- Database size 11,773,893,655 bytes. `frozen_xid_age` 98,032,170. Extensions: `pg_stat_statements` 1.10 and `plpgsql`.
- Settings against the machine. The compose file pins cpuset `0,12`, `mem_limit: 8g`, `shm_size: 1gb`, `cpu_shares` 2048 (`docker-compose.server2-postgres.yml:32-35`). The host has 24 logical CPUs and about 126 GB of RAM. `shared_buffers` is 1 GB, `effective_cache_size` 4 GB, `work_mem` 4 MB, `maintenance_work_mem` 512 MB, `random_page_cost` 4, `effective_io_concurrency` 1, `max_wal_size` 4 GB. The 11.8 GB database does not fit in the 8 GB limit. At the first sample the container cgroup was full of page cache (about 8.2 GB cache, 164 MB RSS) while the host still had about 106 GB available. Raising the limit is not justified by this window: container block read was 6 KB/s.

Sequential scans that continued, and were not the five statements above: `AgentTasks` +766 then +766 (about 50,281 live rows each), `AgentTaskLandNotifications` +660 then +615, `SessionQueuedMessages` +210 then +209, `AgentTaskEvents` +45 then +45. `-- land-reconcile-compiled` (`LandNotificationReconcileQueries.cs:92-104`) added 735 calls, 7,893 ms, 89,002 rows and 0 buffer misses, so it is not those land-notification sequential scans. The owner of the remaining sequential scans was not identified.

`transcript_duplicate_rows` (heap 2.38 GB, 0 indexes, 22 sequential scans) and `transcript_duplicate_ids` (383 MB, 25 sequential scans) were not treated as waste.

## What could not be measured

- Per-statement and WAL I/O time. `track_io_timing` and `track_wal_io_timing` are off. They were not turned on. `blk_read_time` in `pg_stat_statements` is 0 for that reason.
- Which of the historical buffer misses were physical reads, beyond the lifetime contrast above (77.5 GB of container block read against 66.9 billion buffer misses).
- Table growth before this morning. The samples have current sizes, cumulative tuple counters, and the 30-minute insert deltas only.
- Whether the idle 33-day statements, including `session-state.seed` and the unscoped `LIKE`, run outside this half hour.
- `EXPLAIN (ANALYZE)` of the seed, the unscoped `LIKE`, or the slot-owed query. Their mean times are seconds or their planner cost is hundreds of thousands. They were not executed.
- Which statement wrote the 253–296 MB of temp files in each 15 minutes. Lifetime temp is dominated by `-- rt.diag.pgss` (largest: queryid `-4809325235117685107`, 725 calls, 1,500,854 temp blocks, 230,385 ms).
- A heap dump. The numbers do not call for one.

## Not done, noted

No code was changed and no database object was created. The repair lines above are notes for a later plan, not a change made here.
