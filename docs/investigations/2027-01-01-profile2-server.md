Cards from this profile: CARD-2919, CARD-2920, CARD-2921.

# Desktop server profile, 2027-01-01

Read-only second profile of the live desktop `Antiphon.Server` at `http://127.0.0.1:17202`. Nothing was restarted, no setting was changed, no process was stopped, and no database row was written. Each Postgres session set `default_transaction_read_only=on`, `statement_timeout=15s` and `lock_timeout=1s`. `EXPLAIN ANALYZE` was not run. No memory dump was taken.

What runs is release `28b79c703d706732dfc6ce0dc2802d3c40f59139`. Process pid 64580, `PriorityClass=Normal`, started 2027-01-01 04:35:24Z, logged "Antiphon server starting" at 04:35:41Z, listened at 04:36:17Z, and the autostart log called it healthy at 04:36:20Z. Startup run id `5719b937d15846df8bbed9f90e2c6d0b`. The machine has 8 logical CPUs. The desktop session runner (pid 108248) has been up since 05:25:58Z. server2 was still on `47f2f8a085` until about 07:00Z, so disk and phone-home numbers from that host are not an "after" for this release.

`pg_stat_statements` is the whole database, every client, last reset 2026-11-28 10:24:57Z. `GET /api/diagnostics/db-rate` is this desktop process only. Where those two disagree, the gap is other clients. A lifetime mean is history; an after rate is a delta in a named window. Windows below 60s are marked short.

Before numbers are the 2026-12-31 profiles (code `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`). The database before-window is 2026-12-31 08:28:58.637Z–08:42:55.984Z (837s) unless a row says otherwise.

## Before and after

| What | Before | After | Gain |
|---|---|---|---|
| Released-seat scan, CARD-2906 | 837s: queryid `-2788275463497500607`, 98 calls, 0.117/s, mean 146.58 ms, 17.2 db-ms/s, 0 rows, 0 block reads | 05:50:10–05:50:42Z (32s, short): +4 calls, 0.125/s, added time under 0.05 ms, 0 rows. Index `IX_AgentTasks_ReleasedSeatAnswer` +4 scans, 0 tuples. Same text, same queryid | The 147 ms scan and about 17 db-ms/s. Lifetime mean 130.9 ms is the old history, not this rate |
| Delivered-spill full-row load | 837s: queryid `-2185871777125623649`, 1,510 calls, 1.80/s, mean 20.79 ms, 37.5 db-ms/s, 0 rows | That queryid did not move from 05:41:11Z through 05:50:42Z. Index `IX_SessionQueuedMessages_DeliveredSpillReceipt` +274 scans in the 32s (8.5/s), 0 tuples read in its lifetime | The old statement stopped. The replacement's own time was not isolated; it is not among the expensive statements, and the index reads no tuples |
| Interrupted-sent full-row load | 837s: queryid `4898062500333244076`, 944 calls, 1.13/s, mean 25.35 ms, 28.6 db-ms/s, 0 rows | That queryid did not move across the same span. Index `IX_SessionQueuedMessages_InterruptedSent` +1,136 scans in the 32s (35.4/s) and +29 tuples | The old statement stopped. The new probe runs much more often than the old one. Its statement time was not isolated, so this is not a measured time gain |
| Task short-id `Id::text LIKE` | 837s: queryid `8083665458927411775`, 147 calls, 0.176/s, mean 96.57 ms, 17.0 db-ms/s | That queryid did not move. Replacement queryid `5716211631039582551`, `SELECT Id FROM AgentTasks WHERE Id >= $1 AND Id <= $2 LIMIT $3`: 455 calls, 15.4 ms total, mean 0.03 ms, 455 rows. Zero of those calls fell in the 32s window (short) | A call that used to take ~97 ms now averages 0.03 ms. Yesterday's 17 db-ms/s is gone. The 32s window is too short to re-check the cadence |
| Workspace-slot owed load | 837s: queryid `6123246052552756424`, 13 calls, mean 723 ms, 11.2 db-ms/s, 46 rows, +3.28 GiB of `shared_blks_read` | That queryid did not move. In-process db-rate 05:45:43–05:49:43Z: `SELECT a.Id FROM AgentTasks LEFT JOIN ...` 3 calls, mean 1,013 ms, 10.1 db-ms/s. Index `IX_AgentTasks_UnreleasedWorkspaceSlot` +1 scan and +99 tuples in the 32s | The full-row toast read stopped. Database time did not. Three calls is a short sample; the mean is slower than yesterday's 723 ms |
| `npm install` at boot, CARD-2907 | 2026-12-31 boot: 63.9 s, packages already current, audit still ran | This boot: 61.7 s. Log: `node_modules has no verified install`. Stamp `client/node_modules/.antiphon-install.json` was absent and was written at 04:32:33Z (192 bytes; contents not read) | About 0 on this boot. The skip can apply on the next boot. That boot was not measured, because this process was not restarted |
| AppHost `dotnet build` | 154.1 s, inside the outage | 158.6 s (`process-wait build` in `apphost.log`). Old server shut down 04:31:15Z, new AppHost process 04:32:33Z, listen 04:36:17Z | 0. The build still runs after the old server has stopped |
| Logon to healthy | 4 min 44 s (2026-12-31 05:10:38Z–05:15:22Z) | 4 min 58 s (04:31:22Z–04:36:20Z). Shutdown-to-listen was 5 min 2 s | None. One boot each |
| Server host-start | 24,731 ms, not split by service | Envelope 35,656 ms. Of the 98 hosted services in this run, `SessionStateWarmupService` is 32,884 ms and `GenericWebHostService` is 2,441 ms. The other 96 sum to about 0.1 s. Logged service time sums to 35.4 s | Not a reduction. The 25 s is now a named 33 s warmup. Seed statement queryids `-5883336755702543736` and `-6625859212254638847` did not run (same call counts as yesterday) |
| Migrate during setup | 2,744 ms | 4,155 ms | 1.4 s slower on this one boot. The new indexes are a plausible cause; that was not timed separately |
| Desktop priority, CARD-2895 | The repair is not in this supervisor (CARD-2916) | Server pid 64580 is Normal. Supervisor `cmd` pid 85484, session runner pid 108248, and the PtyHost processes are BelowNormal. No MSBuild or VBCSCompiler process was running at 05:38Z or 05:46Z | Nothing to score. No build was in flight, so a BelowNormal build was not observed |
| Quarantine and released-slot build output, CARD-2908 / 2910 / 2912 | Ledger sum 114.6 GiB and 20 directories still on disk (2026-12-31). That figure was a ledger sum, not a tree walk | Not measured again. The server2 runner is still the old build until about 07:00Z. Trees were not walked | No after number. An unchanged ledger would mean "not deployed", and this round did not re-read it |
| One frame per transcript line, CARD-2909 | One socket, 231 KiB/s, about 1,751 bytes per transcript event, 135 events/s (2026-12-31 08:03:51Z–08:04:36Z) | Not measured on the wire. The desktop runner's window since 05:26Z is too short, and the server2 runner is the old build. The server log has 0 lines mentioning `antiphon.transcripts.v1` | No after number |

## Five costs now

Ranked by time in the desktop hour 2027-01-01 04:50:43Z–05:49:43Z (60 minutes, 0 gaps), with the hotter 05:45:43–05:49:43Z window beside it. Database time is this process's `db-rate`, except where a row is a `pg_stat_statements` delta.

### 1. Turn-end ApiCallId lookup, 88 db-ms/s

Measured, in-process, this desktop. Hour: 98,340 calls, 27.3/s, mean 3.23 ms, 88.2 db-ms/s, 0 rows/s. The five minutes to 05:49:43Z: 21,330 calls, 71.1/s, mean 3.91 ms, 278 db-ms/s, 0 rows. The following 32s (05:50:10–05:50:42Z, short) added 32 calls and 0.8 ms, so the burst had already ended; that quiet slice is not the rate. `AdmitActionsAsync` was 14.3% of sampled commands over the hour and 24.8% in those five minutes. `DrainCoreAsync` was 12.3% and 21.0%. `PersistTranscriptCoreAsync` was 7.0% and 11.6%.

Shape: `SELECT t."ApiCallId" FROM "TranscriptEntries" WHERE AgentSessionId=$1 AND Kind=$3 AND ApiCallId IS NOT NULL AND ApiCallId = ANY ($2)`. Queryid `104698661404221394`. A 43s delta at 05:41:11Z was 58 calls/s, mean 4.03 ms, 235 db-ms/s, 0 new rows, about 150 buffer hits per call.

Where: `SeenTurnEndApiCallsAsync` (`server/Infrastructure/Data/AgentSessionRuntimeStore.cs:297-300`), called from `AdmitActionsAsync` (`server/Application/Services/AgentSessionRuntime.cs:1740-1742`) for every admitted batch that carries turn-end API ids.

Smallest repair: keep the session's already-seen turn-end API ids in memory and skip this round trip when the batch cannot add one. Expected gain: the 88 db-ms/s, and the bursts that reach ~280 db-ms/s. Risk: a set that survives a duplicate stored by another writer would admit a second action. Easy if the set is loaded from this statement once and then trusted only for this process.

### 2. Orchestrator session list, 29 db-ms/s and a 1–3 s stall each minute

Measured. Hour: 62 calls, once a minute, mean 1,689 ms, 29.1 db-ms/s, about 3,190 rows per call. Five minutes: 7 calls, mean 1,538 ms, 35.9 db-ms/s. The 32s window caught one call: +1,112 ms and +3,148 rows.

Shape, confirmed in `pg_stat_statements` queryid `8286574095819312021`: `SELECT Id, StandingAgentId, Status, SessionBackend, CardId, OrchestratorInstructionsVersion, StartedAt, LaunchResumedAt, (SELECT max(CreatedAt) FROM TranscriptEntries WHERE AgentSessionId = a.Id)`.

Where: `ListSessionsAsync` (`server/Infrastructure/Data/OrchestratorInstructionsStore.cs:45-62`). The correlated `Max` is the per-session transcript scan.

Smallest repair: one grouped max for the id list, or a last-transcript time stored on the session, instead of a correlated max per session. Expected gain: most of the 29 db-ms/s and the once-a-minute stall (this hour's mean 1.7 s; an earlier slice of the same hour reached 3.4 s). Risk: a coarser timestamp refreshes instructions late. Easy as a query change; a stored column has to move on every transcript insert.

### 3. Slot-owed discovery is still about a second

Measured as far as the new statement. The old full-row queryid is frozen, so the toast read has stopped. The statement that replaced it is still in the five-minute top: `SELECT a."Id" FROM "AgentTasks" AS a LEFT JOIN (` a nested `AgentTaskEvents` projection, 3 calls, mean 1,013 ms, 10.1 db-ms/s, almost no rows. The new partial index was scanned once in the 32s and returned 99 tuples. Three calls is a short window.

Where: `WorkspaceSlotReleaseStore.Owed` (`server/Infrastructure/Data/WorkspaceSlotReleaseStore.cs:16-61`) is still the lateral lease, binding and warning-text joins. `ListOwedAsync` (`WorkspaceSlotReleaseStore.cs:75-82`) selects `Task.Id` first, which avoids detoasting `Goal` on a miss and does not avoid the laterals.

Smallest repair: apply the owed predicate (`RemoteWorkspaceSlotId IS NOT NULL AND RemoteWorkspaceSlotReleasedAt IS NULL`) and `Take(50)` before the lateral text joins. Expected gain: most of the ~1 s and the ~10 db-ms/s. Yesterday's 3.28 GiB of block reads was the toast load and is already gone; this repair is the CPU that stayed. Risk: dropping a lateral changes which slot counts as ambiguous or stuck. Hard, because those laterals are the release decision.

A different owed-shaped statement, queryid `-4963418781042226839`, has a lifetime mean of 29 s (782 calls). It did not move in either window. That mean is history, not the current rate.

### 4. Held-note `min(HoldUntil)`, 10 db-ms/s

Measured. Hour: 7,751 calls, 2.15/s, mean 4.76 ms, 10.3 db-ms/s, about one row per call.

Shape: `SELECT min(HoldUntil) FROM SessionQueuedMessages WHERE AgentSessionId=$1 AND Status=$3 AND DeliveryAttempts=0 AND SourceTaskId IS NOT NULL AND ContentDigest IS NOT NULL AND HoldUntil > $2`.

Where: `CompletionNoteWorkHostedService.FlushAsync` (`server/Infrastructure/Orchestration/CompletionNoteWorkHostedService.cs:206-210`), after every deferred completion flush.

Smallest repair: a partial index on that pending, zero-attempt, held-note predicate, or skip the min when the session has no held note. Expected gain: most of the 10 db-ms/s. The call is already under 5 ms, so this is aggregate time, not a stall. Risk: a partial index that drifts from the predicate leaves a note unscheduled. Easy.

### 5. Pinned-session warmup, 32.9 s of every boot

Measured in this boot's log, not a steady rate. `SessionStateWarmupService` logged 32,884 ms. It is 32.9 s of the 35.7 s host-start envelope. The other hosted services are the 2.4 s web host plus about 0.1 s. There were 0 "could not be loaded" lines. The two `session-state.seed` queryids did not run, so this is not that statement. At 05:37:37Z the process reported `cachedSessions=997`, `loads=1153`, `loadFaults=0`. Those counts are the process lifetime, not a direct count of the warmup's loads.

Where: `StartAsync` awaits `WarmAsync` before the host finishes starting (`server/Infrastructure/Supervision/SessionStateWarmupService.cs:8-11`, `server/Application/Services/SessionStateStore.cs:300-326`). The same warm runs again every minute after that; the later passes are not the 33 s.

Smallest repair: listen first and warm pinned sessions after `ApplicationStarted`. Expected gain: about 33 s off every boot. Host-start would fall to the 2.4 s web host. Risk: a request in that first minute loads its session on demand, which the store already does. Easy mechanically; the current `StartAsync` is a deliberate barrier.

## What is fine

- Released-seat is an index probe now: same cadence, about 0.12/s, added time rounds to 0, one buffer hit per call in the 05:41Z window, 0 tuples from the 8 KB index.
- The short-id cast is gone. The range lookup averages 0.03 ms.
- The old spill and interrupted full-row statements have stopped. Their indexes exist and are scanned. The spill index has read 0 tuples.
- Health was 4–35 ms after the first request of a script, across 05:38–05:50Z, with two slower single samples (143 ms, then 1,024 ms at 05:50:10Z). The sample after the 1,024 ms hit was 14 ms. No trace was started while it was slow.
- GC over the 15 s counter sample (14 intervals, 05:38:23–05:38:37Z): allocation rate average 77 MB/s, max 212 MB/s; GC pause average 0.0037 s per 1 s, max 0.021 s; gen2 heap size stayed at 338 MB. A dump was not taken. Allocations were not split by type or method.
- Prompt-span cache at 05:37:37Z: hit 4,822, cold 24, bypass 0. Session-state cache: hits 67,058, load faults 0.
- This server commits about 4.7 transactions/s. A cluster-wide counter earlier in the hour was hundreds per second; that is other clients, not this process.
- In the hot five minutes, in-process commands were 533/s and `pg_stat_statements` was 558/s. About 25 statements/s are other clients. The frozen repair queryids did not move, so server2 was not still running those old texts during these windows.
- Delegation sweeps. Today's server log has one budget line: a cancel at 04:01:04Z, which is the previous process. After 04:36Z the log has 0 "is still running" (`AgentTaskDispatcher.cs:2329`), 0 "ignored its" budget (`:2423`), 0 "overran its" budget (`:2455`) and 0 "was cancelled at its" budget (`:2464`). The progress probe is still `AgentFilesService.ProbeProgressAsync` (`server/Application/Services/AgentFilesService.cs:66` git status, `:94` fifty commits). This window did not hit the 60 s budget. That does not show the probe is bounded.
- SignalR published no meter in the 15 s sample. Kestrel queued connections stayed 0. The only request-duration series were `GET /health` p95 0.009 s and `GET /api/version` p95 0.0004 s. Those histograms have no counts, so route total time over the hour cannot be computed from them. No other route appeared in that 15 s.
- Lifetime CPU at 05:37:37Z was 2,527 s over 3,733 s of uptime, 0.68 of one core (yesterday 0.69). A quiet 40 s during the second script was 0.41 of one core. Working set was about 1.3–1.4 GB.

## What this round could not attribute

CPU by method is still unresolved. `dotnet-trace collect --profile cpu-sampling` does not run on this Windows host (the profile is rejected). A 20 s `Microsoft-DotNETCore-SampleProfiler` trace (one at a time, health 35 ms afterwards) was 96.4% exclusive `Missing Symbol`. `PortableThreadPool.WorkerThread.WorkerThreadStart` was 37.8% inclusive and under 1% exclusive. Five `dotnet-stack report` snapshots from 05:45:58Z to 05:46:32Z, health 4–19 ms between them, show threads waiting: the main thread in `Host.Run`, the inbound consumer blocked in Kafka `Consume`, and thread-pool waits. `EnsureAgentBoardsAsync` is on the main thread's stack because startup awaited it before `Run` (`server/Program.cs:360-361`); it is not a live query. One snapshot included `WorktreeManager.LoadMetadataRecordsAsync`. These are wait stacks, not an on-CPU ranking.

The replacement spill and interrupted id statements were not separated from the index scan counts. The scans are real (8.5/s and 35.4/s in the 32 s). Their execution time is not.

Route totals over a working hour, SignalR bytes, allocation types, the quarantine ledger, and phone-home frame bytes were not measured. The reasons are in the table.

Also in the hour, not ranked: transcript `INSERT` 11.3 db-ms/s at mean 19.6 ms (0.58/s), and the tagged `land-reconcile-compiled` statement 10.0 db-ms/s at mean 10.4 ms. A wide `AgentTasks` column list in the five-minute window was 35 calls, mean 85 ms, 9.9 db-ms/s; its caller was not pinned.

The 15 s exception counters were small: `RepositoryNotFoundException` average 0.36/s, `TaskCanceledException` 0.20/s, `OperationCanceledException` 0.11/s. Thread-pool work items averaged 2,661/s. Neither was tied to a method.

## Not done, noted

No code was changed. The five repair lines above are notes. The npm skip and a build that finishes before the old server stops were not exercised, because that needs a restart. The server2 disk and frame repairs are not on the running server2 runner yet.

## How this was measured

Counters: 15 s of `dotnet-counters` around 05:38Z. Database deltas: two `pg_stat_statements` snapshots at 05:41:11.423Z and 05:41:54.883Z (43.5 s), then the repair queryids and the four new indexes at 05:50:10.116Z and 05:50:42.192Z (32.1 s). In-process rates: `GET /api/diagnostics/db-rate` for 60 and 5 minutes at 05:50Z. Stacks and the sampler were the only attaches, each under 60 s, and each was followed by a health check. Tools stayed in a private temp folder. Query text in this report is the shape only.
