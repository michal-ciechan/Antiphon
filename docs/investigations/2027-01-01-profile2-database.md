Cards from this profile: CARD-2913.

# Production database profile, second round, 2027-01-01

Read-only profile of the production PostgreSQL 16.14 cluster in `antiphon-server2-postgres-postgres-1` on server2. Every session set `default_transaction_read_only=on`, `statement_timeout=30s` and `lock_timeout=1s`. No setting was changed, nothing was restarted, and `EXPLAIN` was not run with `ANALYZE`.

The server that is running is still `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`. The five statements below are the ones CARD-2906 repairs. Those repairs are on master and are not in this process. This table is the baseline for the comparison after the next rollout. Code lines below are that same commit.

`pg_stat_statements` was last reset at 2026-11-28 10:24:57Z (`dealloc` 9, was 8 on 31 Dec). Postmaster start is still 2026-11-18 17:23:47Z. Statement dumps: 2027-01-01 02:17:08.414Z (4,808 statements) and 02:22:34.940Z (4,826 statements), 326.5 seconds. The "now" column is the second dump. The "31 Dec published" column is the lifetime counters printed in `docs/investigations/2026-12-31-profile-database.md`. That profile's statement window opened at 2026-12-31 08:28:58.637Z, so the delta covers about 17.9 hours. Its `pg_stat_statements` total was printed at 08:12:22Z (2,248,315,284 ms). Tonight's total is 2,265,338,699 ms.

A desktop release test was running on the desktop. At 02:21:22Z the only backends were seven idle desktop connections with an empty `application_name`, all opened after 02:15Z, and the profiling session. No desktop statement was active. The overnight rates of the five sit in the same band as the 31 Dec morning window, so this sample is the production server, not that test.

## Baseline: the five known statements

| Statement | 31 Dec published | 1 Jan 02:22:34Z | Delta | About 17.9 h | This 326.5 s |
|---|---:|---:|---:|---:|---:|
| Delivered-spill load, queryid `-2185871777125623649` | 674,647 calls, 2,969,236 ms | 774,119 calls, 5,332,933 ms, 3,225 reads, 0 rows | +99,472 calls, +2,363,697 ms, mean 23.8 ms | 1.54/s, 36.7 db-ms/s | +630 calls, +11,179 ms, mean 17.7 ms, 0 reads, 34.2 db-ms/s |
| Interrupted-sent load, queryid `4898062500333244076` | 431,455 calls, 1,774,574 ms | 492,532 calls, 3,209,596 ms, 74 reads, 1 row lifetime | +61,077 calls, +1,435,022 ms, mean 23.5 ms | 0.95/s, 22.3 db-ms/s | +345 calls, +9,549 ms, mean 27.7 ms, 0 rows, 29.2 db-ms/s |
| Released-seat scan, queryid `-2788275463497500607` | 243,249 calls, 31,762,234 ms, 75,010,753 reads | 252,266 calls, 33,062,779 ms, 75,010,753 reads, 0 rows | +9,017 calls, +1,300,545 ms, mean 144 ms, reads unchanged | 0.14/s, 20.2 db-ms/s | +43 calls, +6,801 ms, mean 158 ms, 0 reads, 20.8 db-ms/s |
| Short-id `Id::text LIKE`, queryid `8083665458927411775` | 224,716 calls, 15,607,528 ms | 230,229 calls, 15,982,083 ms, 21,759,748 reads | +5,513 calls, +374,555 ms, mean 67.9 ms | 0.086/s, 5.8 db-ms/s | 0 calls |
| Slot-owed load, queryid `6123246052552756424` | 189 calls, 131,880 ms, 6,391,877 reads | 1,179 calls, 782,164 ms, 37,080,686 reads, 4,372 rows | +990 calls, +650,284 ms, mean 657 ms, +30,688,809 reads (234 GiB) | once per 65 s, 10.1 db-ms/s, 3.7 MiB/s of buffer misses | +5 calls, +3,472 ms, mean 694 ms, +144,492 reads, 10.6 db-ms/s |

The five added 6,124,103 ms since the published counters, 95 db-ms/s across those 17.9 hours, and 31,001 ms (95 db-ms/s) inside the 326.5 seconds. Statement time grew by 17,023,415 ms from the 08:12 total to 02:22, and the five are 36% of that growth. The two clocks differ by the gap between 08:12 and 08:28, so 36% is the right precision. Short-id did not run in the 326.5 seconds; the 5.8 db-ms/s figure is the overnight one. Slot-owed buffer misses are cache traffic: container block-device 8:0 had read 78,482,792,448 bytes at 02:32:08Z, against the morning profile's 77.5 GB, while this database read 34,977,161 blocks (267 GiB) between 08:12:22Z and 02:17:37Z.

Shapes and call sites are unchanged from the 31 Dec profile. They are not ranked again.

## session-state.seed did not run

Queryid `-5883336755702543736` is still 39,449 calls, 362,996,266 ms, mean 9,201.7 ms, max 195,679.6 ms, 24,182,428,704 `shared_blks_read`. Queryid `-6625859212254638847` is still 13,553 calls, 27,320,332 ms, mean 2,015.8 ms. Both deltas are 0 from the 31 Dec published counters through 02:22:34Z. That is 16% of lifetime statement time and 0% of this night.

What it reads, measured from the SQL at `server/Infrastructure/Data/SessionStateLoader.cs:47-102`, executed at line 111 with the tag `session-state.seed`: one row per requested session, from `AgentSessions` plus laterals on `TranscriptEntries`. The count lateral is capped at 100,000 (lines 45 and 60-64). The newest-timestamp, last-row, end-sequence, end-timestamp, turn-end, turn-title and last-prompt laterals are each `LIMIT 1`. The activity lateral (lines 83-89) is `count(*) > 0`, `count(*) FILTER (WHERE Timestamp IS NULL) > 0` and `max(Timestamp)` over `TranscriptWorkingStateQuery.ActivityPredicate` (`server/Infrastructure/Data/TranscriptWorkingStateQuery.cs:21-32`), which applies `LIKE` and `strpos` to `Text`, with no `LIMIT`.

When it runs, from code: `SessionStateStore.EnsureLoadedAsync` loads only when the cache entry is missing, faulted, or `Missing` and due a retry (`server/Application/Services/SessionStateStore.cs:241-250`). `WarmAsync` (line 300) asks for pinned ids every minute and loads only the cold ones. The pin statement did move in this window (queryid `270918682886195283`, +6 calls, +1,140 ms, 5,964 rows), and the seed did not, so the minute pass found nothing cold. `PublishCommittedAsync` (`server/Application/Services/AgentSessionRuntime.cs:1465-1470`) calls `ReconcileAsync`, which seeds, only when `NeedsReload` is set. Otherwise publication stays in memory. Zero calls for 17.9 hours means the process stayed up and no cached session needed a reload. The next process start pays the cold load. `logging_collector` is off and `log_min_duration_statement` is -1, so the clock time of the historical 39,449 calls was not recovered.

Smallest repair, not done: stop the activity lateral reading every `Text` after the end. Expected gain is the next cold start, bounded by the historical 363e6 ms, and the current rate is 0. Risk: `HasActivity`, `HasNullTimestampActivity` and `max(Timestamp)` are the values that lateral exists to compute. Hard, because those three aggregates are the contract.

## Four new costs

Ranked by execution time added in the 326.5 seconds. All four had 0 `shared_blks_read` in that window, so the time is CPU and row width inside cache. A fifth is not listed. The next movers are statements the 31 Dec profile already named or companions of the five: `INSERT` into `TranscriptEntries` (+4,604 ms, mean 14.2 ms), `-- land-reconcile-compiled` (+3,138 ms, mean 11.0 ms), the six-column `AgentId = ANY` projection (`FailedTaskSessionOwnershipStore.cs:13-31`, +2,566 ms), the pool-release projection (`AgentTaskDispatcherStore.Queries.cs:1009-1017`, +2,399 ms), the full-entity transcript tail (+2,284 ms, mean 6.9 ms, 0.019 ms/row), `t.activity.write` (+2,175 ms, mean 0.87 ms), and the withhold update that runs beside the interrupted sweep (+1,907 ms).

### 1. Prompt text is read to the end of the session

Measured: queryid `6396023664676193705`, 12 calls, +2,718 ms, mean 226 ms, 62,458 rows (5,205 per call), 0 reads. 8.3 db-ms/s. Lifetime 116,306 calls, 27,437,356 ms, mean 236 ms, so this rate is the steady one (about 2.2 calls per minute in this window, and the lifetime mean matches).

Shape: `SELECT Sequence, Text FROM TranscriptEntries WHERE AgentSessionId = $1 AND Text IS NOT NULL AND Kind = $2 AND Sequence > $3 ORDER BY Sequence`. No `LIMIT`.

Where: the same shape is built in two places. `CompletionNoteStamp.RecordReceiptsAsync` (`server/Infrastructure/Data/CompletionNoteStamp.cs:61-70`) filters `UserPrompt`, applies `Sequence > LastDeliveryBaselineSequence` when that floor is set, orders by `Sequence`, projects `Sequence` and `Text`, and breaks in C# on the first text match. Callers include `SessionMessageQueueStore.RecordCompletionReceiptsAsync` (`server/Infrastructure/Data/SessionMessageQueueStore.cs:198-199`). `LandNoteReceipt.FirstReceiptAsync` (`server/Infrastructure/Data/LandNoteReceipt.cs:60-67`) does the same stream-and-break over `LandNoteReceipt.Prompts`. That filter is `Kind = UserPrompt` plus `Sequence > floor` when the note does not accept a queued prompt and the row has a baseline sequence (`LandNotificationStore.FindReceiptAsync`, `server/Infrastructure/Data/LandNotificationStore.cs:31-33`; `ProviderWaitWarningStore.HasReceiptAsync`, `server/Infrastructure/Data/ProviderWaitWarningStore.cs:46-54`). The 12 calls were not split between the two methods. The index `(AgentSessionId, Kind, Sequence)` exists (`server/Infrastructure/Data/AppDbContext.cs:1903-1905`).

Smallest repair: page that read with `Take`, so the server stops when the match is inside the page. Pushing the text test into SQL is a larger change: one caller uses `Contains` and the other uses `PromptSubmissionMatch`. Easy for the page. Expected gain: most of the 8.3 db-ms/s if the match is early. The executor returned 5,205 rows per call, so the C# `break` is not a server-side stop. Risk: a match past the page needs another round trip, and a page that is too small multiplies calls on a late match.

### 2. Retiring a warm agent loads every column of its tasks

Measured: queryid `-7983457985592726819`, 44 calls, +2,514 ms, mean 57.1 ms, 484 rows (11 per call), 0 reads. 7.7 db-ms/s. Lifetime 10,544 calls, 545,805 ms, mean 51.8 ms. The 31 Dec window already saw this shape and did not name the method.

Shape: `SELECT` every `AgentTasks` column `WHERE AgentId IS NOT NULL AND AgentId = ANY ($1) ORDER BY CreatedAt DESC`.

Where: `ListAgentTasksNewestFirstAsync` (`server/Infrastructure/Data/AgentTaskDispatcherStore.Queries.cs:1041-1048`), the only caller, `RetireIdleWarmAgentsAsync` (`server/Application/Services/AgentTaskDispatcher.cs:9952-9960`). The in-memory filter is `OwnsAutomaticPath` (`server/Application/Services/TerminalRunnerSeatReleaseService.cs:61-64`), which reads `RunnerId`, `Status` and `SourceLandingOperationId`. `DistinctBy(AgentId)` keeps the first row, which is the newest only because of the `ORDER BY`. `TryHandleTaskAsync` (line 68) loads the task again by id before it reads anything else. `IX_AgentTasks_AgentId` is partial on `RequestedModelAlias IS NOT NULL` (`AppDbContext.cs:2684-2687`), so this predicate is not that index. `AgentTasks` toast is 208,224,256 bytes for 50,713 live rows.

Smallest repair: project `Id`, `AgentId`, `RunnerId`, `Status` and `SourceLandingOperationId`, and keep `ORDER BY CreatedAt DESC`. Easy. Expected gain: the 7.7 db-ms/s. The 11 rows added no buffer misses, so the time is the width of the full row. Risk: `DistinctBy` keeps a different task if the order changes. `AutomaticEnabled` defaults to false and the query still runs; the flag is applied after the rows are loaded.

### 3. Worktree health reads every task, once a minute

Measured: queryid `176304431125577685`, 4 calls, +1,431 ms, mean 358 ms, 202,854 rows (50,713.5 per call, the whole live table), 0 reads. 4.4 db-ms/s. Lifetime 40,665 calls, mean 250 ms.

Shape: `SELECT Id, Status, RepoPath, WorktreePath, WorktreeBranch, DesktopWorkspaceKind, TaskRefWorkspaceBindingId FROM AgentTasks`, with no `WHERE`.

Where: `WorktreeHealthStore.LoadTasksAsync` (`server/Infrastructure/Data/WorktreeHealthStore.cs:10-16`), called from `WorktreeHealthService.SweepAsync` (`server/Application/Services/WorktreeHealthService.cs:51`). The sweep builds a short-id map from every task (lines 55-57) and then scans repos. `WorktreeHealthHostedService` waits `GitSettings.WorktreeHealthIntervalSeconds`, default 60 (`server/Application/Settings/GitSettings.cs:36`, `server/Application/Services/WorktreeHealthHostedService.cs:70`). Four calls in 326.5 seconds matches that cadence plus the sweep itself.

Smallest repair: raise the interval. The projection is already the seven columns the sweep reads, and a `WHERE` on worktree columns would drop a task whose short id is the only label on a directory. Easy. Expected gain: about 3.5 db-ms/s if the interval moved from 60 seconds to 5 minutes. Risk: a mismatch stays undetected for that much longer. This is detection only; the service does not prune.

### 4. The RefOnly overlap check looks up task ids and finds nothing

Measured: queryid `-6747738081701529102`, 6 calls, +1,399 ms, mean 233 ms, 0 rows, 0 reads. 4.3 db-ms/s. Lifetime 34,846 calls, 5,114,225 ms, mean 147 ms, so the cost is older than this night.

Shape: `SELECT Id FROM AgentTasks WHERE Id = ANY ($1) AND DesktopWorkspaceKind = $2`.

Where: `WorkspaceReservationJournal.OverlapAsync` (`server/Infrastructure/Data/WorkspaceReservationJournal.cs:287-291`). The id list is every task id on the reservation rows already in memory, plus the requesting task. The length of that array was not measured. A neighbouring read of active reservations returned about 4,955 rows per call (queryid `2720861810474358188`, 48 calls, +1,841 ms); that is a different statement, and it is not evidence that this array is that long.

Smallest repair: ask for `DesktopWorkspaceKind` only for ids that can change the fence, or keep the RefOnly id set instead of repeating the lookup. Hard, until the array length is known. Expected gain: up to the 4.3 db-ms/s. Risk: skipping an id removes a RefOnly owner from the overlap fence.

## What is fine

Counters are the `antiphon` database. The database counter sample is 2027-01-01 02:17:37Z against the 31 Dec 08:12:22Z sample (65,115 seconds).

- Buffer hits +2,287,994,802 (288 MB/s) and buffer misses +34,977,161 (4.4 MB/s). Interval hit ratio 98.5%. The morning window was 4.6–4.7 MB/s of misses and 272–279 MB/s of hits.
- Container cgroup v1 at 02:32:08Z: limit 8,589,934,592, usage 8,402,059,264, `max_usage` 8,589,950,976, cache 8,171,458,560, rss 139,464,704, postmaster `VmRSS` 44,980 kB. Host `MemTotal` 132,014,068 kB, `MemAvailable` 110,772,656 kB. The 8 GB limit is full of page cache. Compose still pins cpuset `0,12`, `mem_limit: 8g`, `shm_size: 1gb` (`docker-compose.server2-postgres.yml`). `shared_buffers` 1 GB, `effective_cache_size` 4 GB, `work_mem` 4 MB, `maintenance_work_mem` 512 MB, `random_page_cost` 4, `effective_io_concurrency` 1. Raising the limit is not supported by this window: logical misses were 267 GiB and the container's lifetime block read moved by about a gigabyte from the morning's rounded 77.5 GB.
- `pg_stat_io` since 28 Nov, with `track_io_timing` off so the times are 0. Client-backend relation reads in the normal context are 36,205,235,906, and evictions are 36,205,704,307: `shared_buffers` turns over into the page cache. Background-worker bulk reads are 18,838,101,449, with matching reuses. That bulk figure is historical, the same class as the frozen seed.
- Checkpoints, from `pg_stat_bgwriter` (PostgreSQL 16 has no `pg_stat_checkpointer`): 9,680 timed and 1 requested since 28 Nov, 1,013 buffers per timed checkpoint (7.9 MiB), sync about 975 ms each. Write time averages 113 seconds per checkpoint and is spread toward `checkpoint_completion_target` 0.9. WAL 135,693,198,829 bytes since 28 Nov, 46.7 KB/s.
- Autovacuum was idle at 02:20:40Z (`pg_stat_progress_vacuum` empty). `TranscriptEntries` dead 13,227 of 1,932,569 (0.68%), last autovacuum 2026-12-26, last autoanalyze 2026-12-29. `AgentTaskEvents` dead about 1%, one autovacuum on 2026-12-09, under the 0.2 scale factor. `AgentTasks` dead 8,363 of 50,713, under the threshold of about 10,200. `HostLoadSamples` dead 47,896 of 241,120, just under about 48,300. `AgentTaskLandNotifications` autovacuum count 560, last 2026-12-31 09:16Z, and 98% of its updates are HOT. `SessionRuntimeActions` has 7 live rows and 27,028 autovacuums, the last at 02:20:19Z.
- Database size 11,822,644,247 bytes at 02:32Z, from 11,773,893,655 at 08:12:22Z: +46.5 MiB in 18.3 hours, about 61 MiB/day if that pace held. The daily rate is the extrapolation. `TranscriptEntries` live rows 1,904,649 to 1,932,569 (+27,920 in 18.1 hours, about 37,000/day). Its heap is still 3,428,868,096 bytes and its toast is still 532,135,936, so those rows fit in space already allocated. Sequential scans on that table moved from 354,342 to 354,345. `n_tup_del` 4,226,660 is the 26 Dec duplicate move, not a daily delete rate. `AgentTasks` live 50,267 to 50,713, heap 58,318,848 to 59,203,584, toast unchanged at 208,224,256.
- Toast relation sizes are measured. A per-column split is not. `pg_stats.avg_width` for the wide text and json columns is a planner sample and does not add up to the toast: `HostLoadSamples` toast is 718 MB (about 3 KB per live row) while `CountersJson` and `PayloadJson` average 228 and 87 bytes. `TranscriptEntries.Text` averages 451 bytes with `null_frac` 0.46, and `ToolInput` averages 324. Those two are the transcript toast family. The sample was read without `most_common_vals`, histogram bounds or any value.
- Identical index definitions: 0 groups, the same result as 31 Dec. 460 indexes have 0 scans since 28 Nov and total 69,410,816 bytes. The largest that is not a primary key is `IX_HostLoadSamples_RunnerStoreId_BootId_Sequence`, 50,479,104 bytes, unique, 0 scans, and it is not a constraint index. Its write cost was not isolated from the other `HostLoadSamples` indexes. `IX_TranscriptEntries_AgentSessionId_Kind_Sequence` is 538,230,784 bytes, 289 bytes per estimated tuple, and it has 31,316,239 scans. The two-column unique index on the same table is 200 bytes per estimated tuple. Free space left by the 26 Dec delete was not measured; `pgstattuple` was not run.
- The daily dump. Latest file `antiphon-20261231T075006Z.dump`, 1,705,367,016 bytes, closed 2026-12-31 08:01:36Z. The status record says 911 seconds, 246 tables, plain format, encryption none, server 16.14. Today's 07:50Z dump had not run at 02:32Z. `COPY public."TranscriptEntries"` is queryid `-1282464662929032528`: 39 calls, mean 224.3 seconds, max 724 seconds. The 248 second figure from the previous round is inside that spread. This round did not isolate the 31 Dec call from the other 38. `COPY public."HostLoadSamples"` mean is 63.9 seconds across the same 39 calls. File sizes from 25 Dec through 31 Dec, in bytes: 1,415,914,209; 1,536,625,189; 1,556,424,775; 1,606,551,462; 1,651,025,300; 1,685,351,357; 1,705,367,016. The 26 Dec step is the day the duplicate tables entered the dump. `transcript_duplicate_rows` and `transcript_duplicate_ids` were not judged. Their `COPY` time sits inside the 911 seconds.
- High-frequency writes stayed cheap, as on 31 Dec. The transcript `INSERT` (queryid `4270019584875858173`) added 324 calls at 14.2 ms and 414 buffer reads. `t.activity.write` added 2,506 calls at 0.87 ms.

## What could not be measured

- Per-statement and WAL I/O time. `track_io_timing` and `track_wal_io_timing` are off and were left off.
- Which historical buffer misses were physical reads, beyond the contrast above: about a gigabyte of container block read overnight against 268 GiB of buffer misses. The morning "77.5 GB" was already a rounded lifetime total, so the overnight block-read delta is about a gigabyte, not a byte-exact rate.
- The clock time of the historical seed calls. Statement logging is off.
- `EXPLAIN (ANALYZE)` of the seed, the prompt-text scan, or the slot-owed query.
- Which statement still writes the temp files the morning window saw. This round did not take a second `temp_bytes` sample. Lifetime `temp_bytes` at 02:17:37Z was 587,803,383,635.
- Per-column toast bytes. Relation totals and `pg_stats.avg_width` are above; the width statistic is not the toast split.
- The length of the uuid array in the RefOnly lookup, and how the 12 prompt-text calls split between `CompletionNoteStamp` and `LandNoteReceipt`.
- A heap dump. The numbers do not call for one.

## Not done, noted

No code was changed and no database object was created. The four repair lines and the seed repair are notes for a later plan.
