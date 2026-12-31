# Profile of the running Antiphon server, 2026-12-31

Read-only profile of the desktop production server. No process was restarted, no setting was changed, and nothing was written to the database. The process is `Antiphon.Server` pid 83048, started 2026-12-31 05:14:41 UTC, parent `dotnet` 148564. `dcpctrl.exe` listens on `127.0.0.1:17202` and `[::1]:17202` and proxies to Kestrel on port 52975. `GET /api/version` returned `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`. The process reports 8 logical processors. Working set during the measured hour was 0.87–1.55 GB. At 08:10 the largest working set on the machine was the Docker VM, about 4.4 GB.

Measurements are three 25-second `dotnet-counters` windows (08:00:49–08:01:09, 08:14:42–08:15:07, 08:31:01–08:31:26), two `GET /api/diagnostics/db-rate` reads (a 60-minute window ending about 08:06, and 5-minute windows at about 08:15 and 08:32), `GET /api/diagnostics/startup`, `GET /api/diagnostics/session-state`, and one 15-second `dotnet-trace` (`dotnet-sampled-thread-time`, buffer 16 MB). Health stayed 200. The probes around the third window were 60 ms before and 4 ms after. No second trace and no heap dump were taken.

## The five biggest costs

### 1. Steady database time: about 210–220 statements/s and 230–380 db-ms per wall second

Quiet windows, after the morning dump:

| Window | Statements/s (pg_stat_statements) | db-ms per wall second | In-process commands/s |
|---|---:|---:|---:|
| 5 min at 08:15 | 223.6 | 279.7 | 196.8 |
| 1 min at 08:32 | 207.3 | 226.7 | 180.4 over the surrounding 5 min |
| 5 min at 08:32 | 213.8 | 376.0 | 180.4 (164.1 of them untagged) |

The 60-minute rollup ending 08:06 is 201 statements/s and 477 db-ms/s because it contains the dump described below. In-process lifetime through 08:32 is 2,580,340 commands, 2,289,566 untagged (89%). The call-site sampler's unknown share on the first hour was 0.274. The largest named share was `AgentTaskCheckService.EvaluateAsync` at 3.7% (541 samples). No single method accounts for the rate.

The largest recurring family is an untagged full-row read of `SessionQueuedMessages` that returns no rows. `PgStatLabel` keeps 120 characters (`server/Infrastructure/Data/PgStatLabel.cs:12`), and these statements share the prefix `SELECT s."Id", s."AgentSessionId", s."Body", s."CanceledAt", s."CapacityRecoveryActionKey", ...`, so the `WHERE` is not in the label and the C# method was not identified. Several different statements share that prefix.

| Window | Calls | Calls/s | Mean | Rows/s | db-ms/s |
|---|---:|---:|---:|---:|---:|
| 60 min to 08:06, hottest of the family | 5,632 | 1.57 | 24.1 ms | 0 | 37.8 |
| 5 min at 08:15, two statements | 475 and 190 | 1.98 and 0.79 | 27.5 ms and 23.3 ms | 0 | 54.5 and 18.5 |
| 5 min at 08:32, two statements | 564 and 412 | 1.88 and 1.38 | 25.9 ms and 28.8 ms | 0 | 48.8 and 39.6 |

Together the two expensive members are about 70–90 db-ms per wall second, roughly a quarter to a third of quiet database time. A third member of the same prefix in the 08:32 window was cheaper (319 calls, mean 6.1 ms, 6.8 db-ms/s).

Smallest repair: tag that statement, or keep more than 120 characters of the redacted shape, then stop selecting `Body` on the path that returns no rows. Expected gain: about 70–90 db-ms/s once the right statement is the one changed. Risk: the truncated label matches every full-entity read of this table, so changing the wrong method would drop a body a caller still needs.

### 2. Process CPU: 0.69 of one core for the life of the process, method unknown

From 05:14:41 to 08:31:00 the process used 8,145 CPU-seconds over 11,779 wall seconds, 69% of one core (about 9% of the 8 reported processors). The three windows:

| Window | User + system CPU per 5 s | Fraction of one core | Notes |
|---|---:|---:|---|
| 08:00:49, during the dump's tail | 1.15 + 0.17 s, worst 1.34 + 0.22 | 0.26 average | Allocations 22 MB/s |
| 08:14:42, after the dump | 1.85 + 1.13 s, worst 2.92 + 3.44 | 0.60 average, 1.27 worst interval | Allocation counter read 0 while gen0 collected 2.25 times per 5 s, so the 0 is unusable |
| 08:31:01 | 1.62 + 0.68 s, worst 1.89 + 0.88 | 0.46 average | Allocations 30 MB/s. Process CPU delta over the same 25 s was 11.2 s, 0.44 of one core |

Thread-pool work items were about 1,600/s, 4,500/s (one interval 10,570/s), and 1,500/s. Queue-length delta was 0, 0, and within ±3 per 5 s. Lock contentions were 2.7/s, 3.3/s, and 1.6/s. GC pause time was 0.3% of the interval, 2.2% (worst 0.35 s in one 5 s interval), and 0.3%.

A 15-second `dotnet-sampled-thread-time` trace (wall-clock stacks, about 1 kHz, including idle threads) attributed 92.7% exclusive to unresolved symbols. `PortableThreadPool.WorkerThreadStart` was 35.7% inclusive and 0.16% exclusive. That profile does not name the methods using the CPU. On this `dotnet-trace` build, `cpu-sampling` applies to the Linux collector only, so it was not a second attempt.

Smallest repair: none until a symbolicated CPU sample names the methods. Expected gain: unknown. Risk of guessing a method from the unresolved trace: high, and no change is proposed.

### 3. Logon-to-listen wall clock: 4 min 44 s, mostly an unconditional build and npm install

Autostart began 2026-12-31 05:10:38 (pid 129348) and logged healthy at 05:15:22. The previous process logged shutdown at 05:10:33. The new `Antiphon.Server` process did not exist until 05:14:41 and logged "Now listening" at 05:15:20.942. The same shape is in the 2026-12-29 autostart (npm 68.6 s, healthy 4 min 44 s after that morning's start).

| Piece | Measured | Where |
|---|---:|---|
| Docker info, network, compose | 0.37 + 0.39 + 0.22 s | autostart `LIVE_TIMING`, and Postgres bring-up was skipped |
| `dotnet restore` of the AppHost | 4.08 s | `scripts/lib/Antiphon.Nightly/DevAspire.cs:242` |
| `npm install` in `client/` | 63.9 s | `DevAspire.cs:258-263`. The log says the packages were already up to date (825 packages audited) |
| `dotnet build` of `Antiphon.AppHost` | 154.1 s (MSBuild 00:02:33.61, build slot held 154 s) | `DevAspire.RunAppHost`, `DevAspire.cs:434-446`. The build compiles the server project |
| AppHost's own host-start | 8.37 s | AppHost `LIVE_TIMING` run `088f5af6db54485286989d7760d75ad6` |
| Server process, start to listen | about 40 s | phases below |

Server phases for run `3f0c2cd2badb4adcb9fe7b3fc84ada3f` (`GET /api/diagnostics/startup`):

| Phase | ms |
|---|---:|
| config-load | 1,042 |
| host-build | 359 |
| database-connect | 277 |
| db-create | 358 |
| migrate | 2,744 |
| seed | 399 |
| setup (envelope around connect, create, migrate, seed) | 11,495 |
| host-start | 24,731 |
| listeners-ready | 0.003 |

`setup` leaves about 7.7 s unnamed after those four children. `host-start` (`src/Antiphon.Observability/LiveTiming.cs`, `ObserveHostStartup`) is the wait from just before `app.Run()` until the host reports started, and it is not split. "Antiphon server starting" (`server/Program.cs:576`) is at 05:14:56.228, and listening is 24.7 s later, which matches `host-start`.

The autostart script's 90-second dashboard poll logged "not found after 90s" and overlaps the build. It is not another 90 seconds on top. Restore, npm, and the build already add to 222 s and land the AppHost start at about 05:14:29.

Smallest repair: skip the AppHost `dotnet build` and the client `npm install` when the outputs and the lockfile are unchanged. Expected gain: about 218 s off this morning's 284 s wait. Risk: a wrong skip check would boot a stale server or a stale client bundle.

### 4. Released-seat id scan: mean 146–159 ms, zero rows, about 19 db-ms/s

`ListReleasedSeatAnswerTaskIdsAsync` (`server/Infrastructure/Data/AgentTaskDispatcherStore.Queries.cs:785-789`) selects `AgentTasks.Id` where `ReleasedSeatAnswerId` and `ReleasedSeatAnswer` are both not null, ordered by `ReleasedSeatAnswerAcceptedAt`. The snapshot lists those properties at `server/Migrations/AppDbContextModelSnapshot.cs:1325-1340` and has no index on them.

| Window | Calls | Calls/s | Mean | Rows/s | db-ms/s |
|---|---:|---:|---:|---:|---:|
| 60 min to 08:06 | 408 | 0.113 | 156.8 ms | 0 | 17.8 |
| 5 min at 08:15 | 35 | 0.15 | 145 ms | 0 | 21.2 |
| 5 min at 08:32 | 35 | 0.117 | 159.1 ms | 0 | 18.6 |

408 calls in an hour is about once per 8.8 s. The maintenance loop waits `PollIntervalSeconds` (5) and then runs the sweeps, so one scan per pass matches the count. Every observed call returned zero rows. This time is inside the database total in cost 1.

Smallest repair: a partial index on the two filtered columns, or skip the scan when a cheap existence check is empty. Expected gain: about 19 db-ms/s and one 150 ms stall per maintenance pass. Risk: an index on a table whose matching rows are currently zero stays small as a partial index; a full index would be written on every task update.

### 5. Short-id lookup casts every task id to text: mean 102 ms, 43 db-ms/s in one window

`AgentTaskStore.ResolveTaskIdAsync` (`server/Infrastructure/Data/AgentTaskStore.cs:364-384`) looks up an 8-character id with `t.Id.ToString().StartsWith(prefix)` and `Take(2)`. The statement shape is `SELECT a."Id" FROM "AgentTasks" AS a WHERE a."Id"::text LIKE $1 LIMIT $2`.

In the 5 minutes at 08:32: 128 calls, 0.427/s, mean 101.6 ms, 43.4 db-ms/s, 0.43 rows/s. That was the second statement by database time in that window. It was absent from the top five of the 08:15 window, so this rate is a burst, not the all-day rate. The time is inside the database total in cost 1.

Smallest repair: resolve the short id without casting every uuid to text. Expected gain: up to about 43 db-ms/s while lookups run at this rate. Risk: the replacement has to keep the 0-match and 2-match results (`NotFoundException` and `ConflictException`).

## Delegation sweeps and the 60-second budget

`SweepBudgetSeconds` is 60 and `SweepAbandonGraceSeconds` is 30 (`server/Application/Settings/DelegationSettings.cs:757` and `:765`). `RunSweepAsync` (`server/Application/Services/AgentTaskDispatcher.cs:2316-2424`) cancels the sweep token at the budget. If the sweep returns after the cancel, `ObserveSweepAsync` logs that it was cancelled at its budget (`:2461-2463`). If the sweep is still running after the budget plus the grace, the tick logs that the sweep ignored its budget and was abandoned (`:2420-2423`) and later ticks log that it is still running. A cooperative cancel therefore has a cancel line and no still-running line.

Counts of `was cancelled at its 60s budget`, by hour (UTC). These match the hinted daily totals of 13, 10, 25, and 3.

| Day | Cancel lines | Hours |
|---|---:|---|
| 12-28 | 13, all delivery watchdog | 01, 10, 11, 12, 14, 15, 16, 18, 20 (3), 23 |
| 12-29 | 10: watchdog 8, settle deferred reports 1, superseded check notes 1 | 01, 02, 03 (2), 10 (2), 11, 21, 22 (2) |
| 12-30 | 25: watchdog 11, progress stall 11, settle 3 | 01 (2), 02, 03 (4), 04 (3), 05 (2), 07 (2), 08 (8), 09 (2), 10 |
| 12-31 through 08:32 | 3: watchdog at 05:57 and 05:59, settle at 05:58 | hour 05 only |

A maintenance pass every few seconds means on the order of 10,000 passes a day. These cancels are tens per day. The hours are spread across the day. The 12-31 dump window (file closed 08:01:36) has no cancel line. The 12-30 hour-08 lines start at 08:16, after that day's dump file closed at 07:59:54.

12-30 is the day a sweep ignored the token. Progress stall was abandoned 6 times (04:54, 05:15, 08:17, 08:20, 08:22, 08:28) and settle deferred reports once (04:51). Still-running samples for progress stall: 14, ages 99–161 s (hour 04: min 103, max 117; hour 05: min 99, max 106; hour 08: min 104, p50 130, max 161). Watchdog and settle have cancel lines and no still-running line on these four days, so they returned on the cancelled token. Progress stall sometimes returned at the budget (the 11 cancel lines) and sometimes stayed out past the 90 s grace.

`DetectStalledProgressAsync` (`AgentTaskDispatcher.cs:4584`) lists open clock tasks and, per task, calls `ProbeStalledProgressWorkspaceAsync` (`:4724`). That probe runs only after `StallMinutes`, only for a desktop binding, and only when the session is working; it then calls `ProbeProgressAsync` (`server/Application/Services/AgentFilesService.cs:53`), which awaits git discovery, git status, and 50 recent commits (`:59`, `:66`, `:94`) with the sweep token. A suspected stall also awaits a transcript catch-up and probes again (`:4636-4637`). The per-task catch (`:4612`) lets `OperationCanceledException` escape once the budget token is cancelled, so a call that honors the token ends the sweep near 60 s. A call that does not return by 90 s is the abandon. The log names the sweep and the age. It does not name which await was still inside.

Smallest repair: give the git probe a deadline inside the 60 s budget. Expected gain: those abandoned sweeps stop occupying a scope for up to 161 s. The count is 6 abandons on 12-30 and none on 12-28, 12-29, or 12-31 through 08:32, so the steady CPU and database gain is small. Risk: a slow git status that would have cleared a stall is skipped for that tick.

The delivery watchdog (`FailNeverStartedAsync`, `:2579`) loads full tracked `AgentTask` rows via `ListDeliverySuspectsAsync` (`AgentTaskDispatcherStore.Queries.cs:270-275`, no `AsNoTracking`) and can then read a queued body with `Body.Contains` (`:299-309`) and catch up a transcript. The tagged fallback `failneverstarted` has 3 hits since 05:14, so the sweep's SQL is almost all in the untagged mass. It usually finishes inside the budget.

## Outside the server process: the morning dump

`antiphon-20261231T075006Z.dump` closed at 08:01:36, 1.71 GB. The previous mornings closed at 08:04:50, 07:59:18, and 07:59:54. The 60-minute statement list has three one-call `COPY` statements that account for the 07:51–08:01 spike (rows/s up to about 100,000, db-ms/s up to about 4,700, 15-minute rollup 1,172 db-ms/s):

| Statement | Mean | Rows implied by rows/s over the hour | db-ms/s averaged over the hour |
|---|---:|---:|---:|
| `COPY public."TranscriptEntries"` | 248 s | about 1.9e6 | 68.9 |
| `COPY public.transcript_duplicate_rows` | 128 s | about 4.2e6 | 35.5 |
| `COPY public."HostLoadSamples"` | 88 s | about 2.4e5 | 24.4 |

Server C# does not issue these copies. They are the dump (or an equivalent reader), not a server-code defect. The first counter window sat in the tail of this dump and was the quietest CPU window of the three, so the dump is not the process's CPU peak. `transcript_duplicate_rows` is the leftover table from the 2026-12-26 duplicate-row move.

## What is fine

- Prompt-span cache at 08:32: 17,484 hits, 55 cold, 10 tail, 24 full-after-proof, 0 bypass, 0 too-large. The stamp tag is the common path and does not read prompt text.
- Session-state cache: 133,310 hits, 1,470 loads, 0 load faults, 15 live sessions, 0 unknown. Ingest calls 107,655 with 101,925 duplicate batches.
- GC pauses stayed under 1% of the interval in two of the three windows. Gen2 collections were about 0.25 per 5 s. A gcdump was skipped because the pauses do not justify pausing this process, and a full memory dump was never taken.
- Thread-pool queue was not backed up. OS thread count was 65 at the first look. Timers were 138–171.
- HTTP during the windows was sparse. `GET /api/agent-tasks/current-assignment` reported a p95 bucket of 3–14 ms whenever it appeared. Other reported p95 buckets, each rare: `GET /api/agent-tasks/retention-owner/{id}` 0.47 s then 0.26 s; `GET /api/agent-tasks/{id}` 0.34 s and 0.15 s; `POST /api/orchestrators/{agentId}/caller-wake` 0.086 s and 0.26 s; one `POST /api/agent-tasks/` at the 2.0 s bucket. These are the meter's histogram bounds, not interpolated percentiles. Samples 1 and 2 used the tool's default histogram cap of 10; sample 3 raised it to 30 and still showed only two routes, so the short route list is the traffic in the window.
- Kestrel active connections were 0 or 1, queued connections 0. The SignalR and HTTP-connections meters produced no rows in any of the three collects.
- `/health` across this session ranged from 4 ms to 174 ms and stayed 200.
- `SELECT min(s."HoldUntil") ... DeliveryAttempts` is `CompletionNoteWorkHostedService` (`server/Infrastructure/Orchestration/CompletionNoteWorkHostedService.cs:206-210`): about 1.1–1.2/s, mean 4.5–5.8 ms, about 5–6 db-ms/s.
- `land-reconcile-compiled` (`server/Application/Services/LandNotificationReconcileQueries.cs:22`): about 0.8–0.9/s, mean 11–12 ms, about 10 db-ms/s.
- `INSERT INTO "WorktreeResidueRunCandidates"` came in bursts (2,072 calls in the hour to 08:06, mean 3.9 ms, 2.2 db-ms/s; 2,075 calls in the 5 minutes at 08:32, mean 1.5 ms, 10.4 db-ms/s). High call count, small time.
- `INSERT INTO "TranscriptEntries"`: mean about 19 ms, 7–11 db-ms/s.
- Pool flags reported by session-state: pooling on, multiplexing off. The connection string is not in that payload.
- Hangfire recurring registration is mostly every minute or rarer (`server/Infrastructure/Agents/HangfireConfiguration.cs`). Per-job duration was not measured. Serilog lines that mention a job class are not an execution count.

## What was not measured

- The method behind the hot `SessionQueuedMessages` read. The stored label ends before `WHERE`.
- Which methods use the 0.69 core. The one trace has no symbols, and a second trace was not taken.
- Database round trips per HTTP request. Request volume in the windows was too small, and the command sampler spreads across many call sites.
- The awaits inside the 24.7 s server `host-start`.
- Which call inside progress stall kept running to 161 s. The sweep name, the age, and the git probe are known; the blocked frame is not.
- Hangfire job duration.
- SignalR traffic, because those meters published nothing.
- A heap breakdown. LOH in the third window was about 250–287 MB with fragmentation about 117–200 MB. Pauses were low, so a gcdump was not justified on a live server.

## Not done, noted

No code was changed. The repairs above are notes: skip an unchanged AppHost build and npm install; identify then narrow the empty full-row `SessionQueuedMessages` read; index or skip the empty released-seat scan; stop casting `AgentTasks.Id` to text for short ids; bound the progress-stall git probe inside the sweep budget.
