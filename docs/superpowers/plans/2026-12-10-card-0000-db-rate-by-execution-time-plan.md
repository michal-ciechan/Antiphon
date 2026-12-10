# Rank db-rate statements by execution time

Plan task `0ddf5580` (2026-12-10). The task has no card. The filename uses `card-0000` for that unbound task, the same way `2026-12-09-card-0000-stale-working-probe-bound-plan.md` does.

Source base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` (`origin/master` at plan time). Line numbers below were read at that SHA. The audit is `docs/investigations/2026-12-10-database-read-optimisation-status.md` at `6bf2327be3513fa333a88b6b9b800e473870daa0` on `feat/card-task-63b58d9c` (`git show` that path). This plan does not copy that file onto master.

S1 is the only product change in the closed checkpoint list. S2 records a live measurement after that change is the serving process. S3 removes or batches one statement only when that measurement names it. The pins candidate stays behind CARD-1915.

## Ground truth

| What the audit assumes | What `4170e7165` does | Consequence |
|---|---|---|
| The db-rate ring keeps 15 statements a minute by call count, so the ~764 db-ms/s untagged mass has no statement label. Retained statements summed to about 8 db-ms/s. | `DbRateWindow.Fill` sorts by `Calls` descending, then label ordinal, and drops past `MaxStatementsPerMinute` (15) at `DbRateWindow.cs:179-181`. Minute totals and the tag map are accumulated before that drop (`:169-177`). `Tops` builds `ByTime` only from the survivors (`:289-308`). | `top.byTime` is the slowest of the busiest-by-calls, not the slowest statements. The untagged tag total is already complete. |
| A per-statement db-ms/s is missing. | `StatementRate.DbMsPerSecond` exists (`DbRateModels.cs:26-27`). `GET /api/diagnostics/db-rate` already writes `dbMsPerSecond` for every `top.byCalls` and `top.byTime` row (`DiagnosticsEndpoints.cs:110-114`). | S1 does not add a field, a route, or a DTO. The number becomes useful once retention follows time. |
| The tag split is lost with the dropped statements. | `Fold` always keeps the `untagged` operation and folds overflow into it by call count (`DbRateWindow.cs:187-211`). `Operations` still orders `byTag` by calls (`:325-327`). | S1 leaves `Fold` and the `byTag` order alone. |
| The sampler itself throws the heavy SQL away. | `DbRateSampler.SampleAsync` observes the full `pg_stat_statements` snapshot (`DbRateSampler.cs:99-110`). | S1 edits the window, not the sampler SQL. |
| The `AgentSessions` boot-column select is the cut (18.9 queries/s). | The audit measured 0.80 db-ms/s for that statement, about 0.1% of database time. | It is out of this plan. Time ranking may drop it from `top.byCalls`. |
| `session-state.pins` (about 730 rows/call, mean 189 ms) is the 764 db-ms/s. | `LoadPinnedIdsAsync` is tagged `session-state.pins` (`SessionStateLoader.cs:117-122`). `SessionStateWarmupService` calls `WarmAsync` once a minute (`SessionStateWarmupService.cs:16-19`), and `WarmAsync` loads pins then seeds only cold entries (`SessionStateStore.cs:242-250`, `EnsureLoadedAsync` at `:190-200`). 0.017 queries/s times ~189 ms is about 3 db-ms/s. | Pins is already named. It is not the untagged mass. |
| CARD-1915's reader can be reused for pins. | The summary flag `DurableTranscriptSummaryEnabled` does not appear under `server/`. CARD-1915's plan keeps pin arms live inside the seed and leaves `LoadPinnedIdsAsync` untouched (`docs/superpowers/plans/2026-11-14-card-1915-seed-transcript-aggregation-plan.md`, D-4, D-7, "What remains untouched"). | This dispatch does not edit `SessionStateLoader.cs`. |

Live rollup the audit recorded on that master, `GET /api/diagnostics/db-rate?minutes=15`: 159 queries/s, 771 db-ms/s, 2,551 rows/s. A nearby tag split: untagged 121 queries/s, 764 db-ms/s, 2,344 rows/s, mean 6.3 ms.

Placement was read at plan time and is not pinned. `GET /api/runner-defaults` returned HTTP 200, revision 2. `GET /api/session-runners` returned HTTP 200. One catalogue row was draining and not accepting new work. Checkpoints omit `--runner` and `--platform`. Code re-reads both routes at dispatch and still does not pin a host: S1 is portable Unit and starts no runner.

This is not a structural change. The sort stays inside `Antiphon.Server.Infrastructure.Data.DbRateWindow`. No project boundary moves.

## Decisions

- **D-1. Keep statements by total execution time.** In `Fill`, sort `TotalMs` descending, then `Calls` descending, then `string.CompareOrdinal` on the label. Then keep the same 15 (`MaxStatementsPerMinute`). `Tops` stays as it is, so `byTime` is the five slowest survivors and `byCalls` is the ten busiest survivors. The witness below fails on the current call sort and passes after this comparator.
- **D-2. Leave the tag split on call count.** `Fold`, the forced `untagged` bucket, and `byTag`'s call order stay. Rejected: ranking operations by time. The audit already has the untagged total; the missing fact is which statement inside that total costs the time.
- **D-3. Do not add a second ring or a new JSON member.** Rejected: also retaining the top 15 by calls (up to 30 statements a minute) so the boot-column select stays on `byCalls`. That select is 0.80 db-ms/s, and the cap exists so 1,440 minutes stay near the stated memory budget (`DbRateWindow` class comment). Rejected: a `retainedDbMsShare` field. S2 compares the sum of `top.byTime[].dbMsPerSecond` with `byTag` untagged and the rollup. `dbMsPerSecond` is already on each statement row.
- **D-4. S2 is a measurement, and S3 is conditional on it.** After S1 is the process behind `GET /api/diagnostics/db-rate`, record `top.byTime` and the untagged tag. The dominant untagged statement is the retained row whose `PgStatLabel.Operation(label)` is `untagged` and whose `dbMsPerSecond` is at least half of `byTag` untagged `dbMsPerSecond`. That half is the default. If no retained untagged row meets it, or the leader's label is `redacted-utility`, S3 does not run. Code does not guess the SQL from the audit.
- **D-5. Pins wait on CARD-1915.** No pins SQL, no summary reader, and no `SessionStateLoader.cs` edit in this dispatch. A later pins slice starts only after CARD-1915's reader and activation have landed, or that card explicitly releases `LoadPinnedIdsAsync`. Until then a pins rewrite forks the predicate the unlanded seed must keep identical.
- **D-6. Code integrates master by rebase at land.** Do not `git merge origin/master` into the task branch. Do not force-push, amend, or reset a pushed commit. Before land, `git fetch origin master` and require `git merge-tree --write-tree origin/master HEAD` to be clean. This plan branch is not rebased by Plan.

## Slices

### S1 — retention order

Files:

- `server/Infrastructure/Data/DbRateWindow.cs`: the `Fill` comparator only.
- `tests/Antiphon.Tests/Infrastructure/DbRateSamplerTests.cs`: add `Time_rank_keeps_the_slow_statement`.

Commit the witness first, on its own, and run it red. Then commit the comparator and run CP-1.

The witness uses `DbRateWindow` directly, category `Unit`, no database. Baseline at `Start`, second observe one minute later, texts passed on the baseline the same way as `C1987_window_rollups_are_exact`.

- Sixteen statements, query ids 1..16, text `-- rt.cheap.N\nSELECT N` so the label is `rt.cheap.N`. Delta: 1000 calls, 60 ms, 1 row.
- One statement, query id 17, text `SELECT "Id" FROM "Widget" WHERE "Flag" = $1` (no leading tag, no redaction hit, under 120 characters). Delta: 2 calls, 60000 ms, 4 rows.

On the current sort the slow statement is 17th by calls and is discarded. `top.byTime[0]` is a cheap tag. After D-1 it is kept, and these are exact (60-second elapsed, values that divide evenly):

- `Top.ByTime[0].Label` is the widget SQL.
- `DbMsPerSecond` is 1000, `Calls` is 2, `MeanMs` is 30000.
- `ByTag` operation `untagged` has `Calls` 2 and `DbMsPerSecond` 1000. This already holds before the fix; keep it in the same method so a time-ranked `Fold` fails.
- `ByTag` operation `rt.cheap.1` has `Calls` 1000 and `DbMsPerSecond` 1.
- The 1-minute rollup `DbMsPerSecond` is 1016 (`(16*60 + 60000) / 60`).

`C1987_window_rollups_are_exact` stays as written: both of its statements fit under the cap, so `byCalls[0]` remains `rt.witness.a` and `byTime[0]` remains `rt.witness.b`. `C1987_bounds_labels_redact_and_cap` sets milliseconds equal to calls, so the 100000-call row stays the time leader and `byCalls[0]` stays `redacted-utility`.

### S2 — name the untagged leader

No product commit. Code reads `GET /api/diagnostics/db-rate?minutes=15` and `GET /api/version`. The measurement counts only when the version SHA is the pushed S1 SHA. Code does not restart or deploy. A mismatch blocks S2 and skips S3; the pre-change sample is not a substitute.

Record, in the Code report: rollup queries/s and db-ms/s; `byTag` untagged queries/s, db-ms/s, rows/s, calls, mean ms; every `top.byTime` row (label, calls, qps, dbMsPerSecond, rowsPerSecond, meanMs); and the sum of those `dbMsPerSecond` values. Apply D-4. Do not treat the boot-column select or `session-state.pins` as the leader. Those are already named and are the wrong size.

### S3 — remove or batch that statement

Runs only after S2 names one dominant untagged label that is not `redacted-utility`.

Map that label to one call site by searching `server/` for the SQL shape. Zero sites or more than one site stops the slice for a plan amendment. A `TagWith` alone is not the cut: it would move time out of the untagged bucket and leave the 764 db-ms/s in place. The slice deletes or batches that call site in the file that already owns it, with one new red method in that owner's existing test class, committed before the fix.

There is no checkpoint row for S3 until that class is known. Test-design does not invent the filter. If the call site is in the collision set below, stop and report the collision. Do not edit those files from this plan.

### S4 — pins, not this dispatch

Separate candidate. Live cost about 3 db-ms/s, once a minute, ~730 ids, mean ~189 ms, tag `session-state.pins`. It shares `SessionStateLoader.cs` with the unlanded CARD-1915 reader. D-5 is the gate. A later plan measures the pins statement on its own and only then considers a narrower predicate or a maintained pin set. This document does not specify that SQL.

## Collisions

In flight, and untouched by S1:

- CARD-2400: `server/Infrastructure/Agents/SessionRunner/RunnerTerminalSession.cs`, `src/Antiphon.Agents.Pty/GrokStartupReadiness.cs`, and the watchdog loop in `server/Infrastructure/Agents/WatchdogHostedService.cs`.
- CARD-2145 S3/S4: `server/Application/Services/AgentTaskDispatcher.cs` and the `AgentTaskDispatcher.*.cs` partials.
- CARD-2398: phone-home types, including `server/Application/Settings/PhoneHomeRunnerSettings.cs`, `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs`, and the `PhoneHome*` sources under `src/Antiphon.SessionRunner/`.

S1's files are `DbRateWindow.cs` and `DbRateSamplerTests.cs`. S3 stops when the measured call site is any file in that set.

## Existing tests affected

No migration, public DTO, route, operation label, remote script function, or statement budget changes. `tests/impacted-classes.json` does not name `DbRateWindow`, `DbRateSampler`, `DiagnosticsEndpoints`, or `DbRateSamplerTests`. The CARD-1782 impacted-classes table therefore adds no guard row for S1.

Sibling classes stay out of CP-1: `DbRateSamplerWiringTests` (5), `DbRateAvailabilityTests` (3), `DbRateEndpointTests` (1). The class filter is the full name `DbRateSamplerTests`, so it does not select `DbRateSamplerWiringTests`.

## Performance budget

S1 selection is one Unit class, `DbRateSamplerTests`, in `tests/Antiphon.Tests`. The project graph builds the server. No AppHost, web host, Postgres, container, migration, seed, or runner. The new method constructs `DbRateWindow` in memory. There is no shared fixture and no fresh-start witness. Sibling db-rate classes are not downstream coverage for a comparator change; rc can still run them.

Phases for CP-1, each reported separately from slot admission:

| Phase | Budget |
|---|---|
| Container, readiness, migrations, snapshot, data prep, host startup | None. Record them unknown, not zero. |
| Test body and teardown | Under 1 s for seven synthetic methods. No external call. |
| Build | Provisional. The November Linux census at `9147a1fefb6ef28d1a1139a5284a12a919b21b13` recorded median 507 s and p90 784 s (105 builds, mixed load). This class has no measured p95. CP-1's `report.json` is the collection sample. |

`EstimatedMinutes` 14 covers that p90 plus the sub-second body. The importer derives a row timeout of `max(15, 3 * 14)` = 42 minutes. That 3x floor is the tool default, not an R5 measured timeout. Execution that passes 30 minutes, build included and slot wait excluded, is a Debug task with the receipt. Do not batch the red run and CP-1 into one command: they are two commits and two builds. The red method is one exact filter through `scripts/antiphon build-slot` (one lease), with `UseAppHost=false`. On the Linux runner also set `TEMP=/tmp` and `ANTIPHON_LINUX_COMPILER_POLICY=0`.

S2 is one HTTP GET. No build and no test. S3 has no duration until its class is known; it must stay a single class row under 30 minutes or split with a Debug task. S4 has no run in this dispatch.

No selection here is expected to exceed 30 minutes. There is no `totalTimeoutMinutes` override. One row at 14 minutes derives a total of `2 * 14 + 10` = 38 minutes.

## Verification design

Test-design follows this plan and may revise `EstimatedMinutes` from the CP-1 receipt. The row identity is closed: one class, one witness, the filter and Min below.

V-1 is `Time_rank_keeps_the_slow_statement`. Run it on the witness-only commit, before the comparator:

`scripts/antiphon build-slot --label dbrate-red -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/Antiphon.Tests.Infrastructure/DbRateSamplerTests/Time_rank_keeps_the_slow_statement'`

Expect the `ByTime[0]` assertions to fail and the process to exit non-zero. A green red-run means the witness does not prove the old sort. Zero tests is not a red result.

On the fix commit, run CP-1 with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-0000-db-rate-by-execution-time-plan.md --expected-source-sha <full HEAD> --rows CP-1`, then `wait` until the exit is not 75. Do not wrap that tool in `build-slot`. Native output only; the row's `bin-c0ddf-dbrate/` is the checkpoint output.

Min 7 is the six existing `[Test]` methods plus V-1. None use argument expansion. The method name is not a suffix of another method in the class.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c0ddf-dbrate/` | portable-db-rate | `/*/Antiphon.Tests.Infrastructure/DbRateSamplerTests/*` | V-1 | 0 failed, executed 7 | 7 | 14 |
