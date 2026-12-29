# Where the time goes on server2

**The queue is real.** In a day of checkpoint receipts, **862.7 run-minutes** passed with work waiting for admission and nothing else executing in that run. The largest single build target was `tests/Antiphon.Tests` at **624.2 build-minutes**. All apparent same-worktree repeat builds with matching recorded inputs together cost **46.1 build-minutes**. That last figure is a ceiling on the measured candidates. The data favor investigating queue pressure and the large test project first.

Investigation `46d383ff` • 2026-12-29 • source `1af76c53cc95f56974a14600198efffb3d56dca1` • server2 • UTC window **[2026-12-28 15:58, 2026-12-29 15:58)**. No builds, tests, deployments, board writes or settings changes. The runner was serving the release check. Source references below are at the inspected base unless specified.

## What the reported delays measure

* **157 seconds reproduced.** Task `24b34eb4`, session `e02d743b-c1bb-4247-87ac-3bcc8e33088c`, transcript tool call 298 and result 299 at 14:16:54.127, group `other`, run `20261229-133501-8887`. The selection was non-unused builds with `slot=granted`. Their waits total **1,893 s / 12 = 157.75 s**. The builds took 242.12 s in total, mean 20.18 s, range 17.17–23.81 s. The preceding `gate-other` run `20261229-122639-a4c2` averaged 138.63 s waiting and 19.45 s building over 19 grants. These are two busy groups of the cut. Across 1,128 timed checkpoint builds the mean wait was **65.9 s**, median 47 s, p95 208 s. Mean build 61.4 s, median 27.55 s, p95 250.35 s. Waiting exceeded building on 618.
* **Two minutes become nearly five.** Task `472dc156`, run `20261229-061404-5606/report.md:110-111`, SHA `4af05612ef3bbdf008421217dd2efb76991063d9`. The two original receipt lines below give 126 s waiting, 24.58 s startup, 121.61 s between first case start and last case end, 12.25 s teardown and about 5.79 s of other execution. The row already shared a build. Rounding and clock boundaries account for the 0.15 s difference from 290.383 s wall.
* **Long reviews differ.** Review `08eac14b` took 86.1 min from dispatch to completion. Its ten-row `20261229-045437-bffb/report.md:7-8,36,46` took 58.4 min, including 30.5 min waiting alone. CP-7 reports 442 s combined wait for a 0.20 s case window. Review `22337732` took 73.2 min. Its two runs `20261229-133340-d705/report.md:99` and `20261229-142001-0701/report.md:43` took 66.1 min over 16 + 8 rows, with just 5.4 min waiting alone. Both exited 1. The exact hour-long twelve-row Review was not identifiable. The one Review with twelve measured case windows, `24d0db54`, took 41.6 min.

```text
CHECKPOINT-TIMING CP-23 waited=126s executed=164.230s wall=290.383s
PHASES CP-23 slotWait=126s build=0s startup=24.579187s testsWall=121.6133721s teardown=12.2462293s hostWall=158.4387886s
```

The 157.75 s run was stopped (`supported-stop`, exit 130, 17 green, one red, 28 canceled). Its 41.34 min report wall includes 31.55 summed build-wait minutes and 38.27 summed row-wait minutes that overlap. The budget only registered 12.87 min waiting alone (`report.md:97`, 2,228.774 s budget wall vs 2,480.610 s report wall). Stopped runs can have time outside the budget. It would be wrong to promise nearly 70 minutes back on that run.

## Observed day

Of 170 dispatched tasks in scope, 155 succeeded with both lifecycle timestamps inside the window. Their dispatch-to-completion intervals total **6,724.6 task-minutes**. Taking the union of whole checkpoint intervals within each of those tasks accounts for **3,162.2 min (47%)**. The other 3,562.4 min include wrapper work, gaps in evidence, reading, editing and other activity. No time attribution to the model or to idle time is possible from that difference.

The wider receipt cohort includes unsuccessful and ongoing tasks. It contains **363 whole reports from 108 tasks**, 224 with exit 0 and 139 with other exits. Their summed wall is 3,635.0 min, or 3,604.6 min after merging overlaps per task. Of these reports 285 have a run budget (3,410.6 min wall), 77 are standalone and one canceled group lacks a budget. **25.3%** of budgeted report wall was admission-only. Twenty budgeted reports exceeded 30 minutes, including seven Review and six Custom runs. These timings describe historical outcomes and convey no verification credit.

| Stage | Tasks with reports | Reports | Wall | Waiting alone¹ | Sum of waits | Build | Startup | Tests | End |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Code | 50 | 259 | 2,014.4 | 411.8 | 1,088.9 | 692.3 | 198.8 | 610.6 | 71.7 |
| Review | 37 | 52 | 901.0 | 201.8 | 713.2 | 288.2 | 95.7 | 376.8 | 34.2 |
| Custom | 15 | 39 | 538.5 | 174.9 | 460.1 | 114.2 | 61.6 | 191.9 | 15.7 |
| Merge | 2 | 6 | 90.2 | 45.8 | 87.3 | 22.9 | 2.8 | 13.6 | 0.4 |
| Debug | 3 | 6 | 88.3 | 27.1 | 27.1 | 36.8 | 3.8 | 12.8 | 0.6 |
| Investigate | 1 | 1 | 2.6 | 1.3 | 1.3 | — | — | — | — |
| **Total minutes** | **108** | **363** | **3,635.0** | **862.7** | **2,377.9** | **1,154.4** | **362.7** | **1,205.9** | **122.5** |

¹ `budget.admissionOnlySeconds` counts time with a waiter and no executing activity in that run (`tools/Antiphon.Checkpoints/Execution/RunBudgetClock.cs:76-81,154-181`). Concurrent runs can still overlap. The budget uses a continuous clock, while individual wait fields report whole seconds. The summed waits include 1,244.0 build and 1,133.9 row minutes, using every recorded grant including 13.1 min on canceled operations without execution figures. Standalone grants contributed 41.6 min. **Never add these columns to infer elapsed task time.**

* Build is `builds[].seconds` including implicit restore and the post-driver source observation. The 1,128 timed producers include 12 failures. Their post-admission execution totaled 1,199.9 min. The extra 45.5 min include preparation and recording. See `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs:507-554,604-657`.
* Startup and end bracket the TRX case window inside monotonic host wall (`Report/PhaseTimings.cs:24-43` under the same tool). The 1,696 measured hosts total 1,691.0 min. The grouped subset has 202.7 further row-minutes outside host wall, mean 7.51 s per timed test row. Thirteen executed rows without phases account for another 49.3 min, including commands and interrupted work. The 76 standalone host timings include three builds with no separate build duration. Their cost remains unassigned. Report finalization, a different clock from test teardown, totaled 31.0 **seconds** on 271 populated budgets.
* The wrapper evidence adds **690.4 min waited** on 713 observed grants and **995.1 min held** on 688 release lines across 832 unique lease IDs. Only 569 IDs have both, totaling 568.8 min waited and 805.1 min held. A wrapper can run compilation, testing, discovery or another command. The ledger keeps that time separate. For example, task `24b34eb4`, `.antiphon/cut29{e,g,h}/listing/*.log`, had 99 discovery leases with 64.6 min summed wait and 9.35 min held. See `cut29g/listing/Antiphon.Tests.log:2,12456`. Some ran concurrently.

### Runs crossing the window

These five runs are **additional** to the whole reports. Units are minutes. For the first two, source observation and execution durations locate the completed steps approximately. The two partially overlapping tests of `f5541d03` contribute 2.9 min of estimated occupancy without a phase split. The last three use the last budget snapshot before cutoff, completed phases only and grants logged by cutoff. Two pending build requests had already spent about 3.8 further minutes in acquisition. Three live grants account for 8.5 further minutes of held time through cutoff without complete phases.

| Task | Run | Wait | Build | Startup | Tests | End |
|---|---|---:|---:|---:|---:|---:|
| 85554b52 | 20261228-154802-19a9 | ~2.9 | 1.6 | 0.2 | 0.1 | 0.1 |
| f5541d03 | 20261228-155120-c556 | ~13.1 | 1.2 | 1.7 | 4.8 | 0.7 |
| 127a40cc | 20261229-150441-03b0 | 22.8 | 11.2 | 2.6 | 12.8 | 0.7 |
| 6f715c85 | 20261229-150851-8ae9 | 65.7 | 15.9 | 11.4 | 27.9 | 4.4 |
| 24b34eb4 | 20261229-152452-01e6 | 37.5 | 6.8 | 3.4 | 18.7 | 1.5 |
| **Increment from available steps** | | **~142.0** | **36.7** | **19.3** | **64.4** | **7.4** |

Including those steps gives roughly **2,520 min waiting, 1,191 building, 382 starting, 1,270 testing and 130 ending** in checkpoint evidence, plus wrappers separately. This is partial coverage of the day.

## What the four slots were doing

**Observed.** The shared `ANTIPHON_BUILD_SLOTS_URL` returned enabled, budget 4, max CPU count 6, memory floor 16,384 MiB. The standing runner’s local counts are a different broker (`docs/ops-http.md:242`, `docker-compose.server2-runner.yml:192-198`). Shared GETs for `/metrics`, `/history` and `/host-load` all returned **405**. No finalized `build-observation/**/events.jsonl` appeared in the window under the checkpoint roots. The journal is opt-in (`docs/testing-and-build.md:2089-2101,2126-2130`).

The 29 surviving in-window executor logs contain 287 grants, 284 releases and 110 carries. For the 26 whole runs with logs, 171 matched leases span 11,927.817 s. The same reports sum to 11,926.962 s of `executedSeconds` and an identical 16,361 s wait. That calibrates total hold time. Per-row source end times can drift from release, especially on stopped runs.

**Estimate.** Four slots supply 5,760 slot-minutes/day. The identified work accounts for about **4,289 slot-minutes (74.5%, about 3.0 slots on average)**. Counting only wrappers with both lines gives 71.2%. This sensitivity check is not a confidence interval.

| Included once | Slot-min | Basis |
|---|---:|---|
| Whole grouped reports | 3,011.3 | 1,199.9 producer + 1,811.4 row execution including command rows, before rounding |
| Standalone | 131.6 | Host wall only |
| Five boundary runs | 150.8 | 8,177.6 s in the three open logs through cutoff + ~870.6 s in the two earlier runs |
| Wrappers | 995.1 | Whole seconds on release, including IDs with a missing grant |
| **Estimated usage** | **4,288.9** | Sum before rounding |

**Unknown.** The remaining capacity includes unseen work. Transcript timestamps record when a tool returned output, sometimes a later display of a log. They cannot place every lease on a second-by-second timeline. No daily percentage of time at 4/4 or idle follows from this sample.

**Why a queue exists even at 3/4.** Of 553 recorded busy responses, 409 showed four holders, 139 showed three and five showed two. Zero recorded refusals cited the memory floor. These are throttled observations conditional on a refusal. At 13:42:31.059, `20261229-133501-8887/executor.log:31` records 3/4 and queue position 8. FIFO grants only within the free-slot window. The head must ask again. Both clients already shorten the advertised 15 s delay to one second per queue position for busy responses (`src/Antiphon.SessionRunner/BuildSlotBroker.cs:102-116`, `tools/Antiphon.Checkpoints/Slots/BuildSlotClient.cs:395-405`, `scripts/lib/Antiphon.Nightly/BuildSlot.cs:720-732`). The delay after each release is unknown.

### Resource evidence and lease safety

* The raw and hourly 24-hour reads of `/api/hosts/server2/load/history` both returned `items=[]`, `complete=false`, `gaps=["binding-unknown"]`. That response precedes the sample query (`server/Infrastructure/HostLoad/HostLoadHistoryService.cs:63-79`). It establishes a gap in this read, with database contents unknown. Local spool authority counts were null. Task dispatch occupancy and load average cannot substitute for lease counts.
* The live 30-minute series intersected the window at 15:30:05–15:57:55, 335 five-second points per metric. Host CPU mean 57.3%, p95 89.9%, peak 94.7% on 24 logical cores. Load1 mean 23.61, peak 36.46. Used memory mean 20.19 GiB, peak 24.44 GiB (`src/Antiphon.SessionRunner/HostStatsStore.cs:208-218`). Earlier one-minute cut samples in `ws-26-d14/.antiphon/cut29g/evidence/load.jsonl:1-117` averaged 21.48 load1, peak 44.42. The first 75 in `cut29h` averaged 25.77, peak 51.16.
* The surviving in-window slice of `/state/host-load/chunk-00000000000000663618.jsonl`, ordinals 663618–663668, covers 15:53:45–15:57:55. Minimum available memory 101.46 GiB, swap used steady at 0.43 GiB, /work free 402.44–404.23 GiB. CPU iowait averaged 1.99%, p95 7.52%, peak 13.90%. No claim about earlier disk latency or daily pressure.
* **Separate live check after cutoff**, 16:06:12–16:06:42. All 13 shared GETs saw 4/4, six waiters and the same four leases. Host CPU was 48.9%, iowait 0.68%, available memory at least 101.3 GiB. The /work device `253:0` (`dm-0`) averaged 0.04 MiB/s read and 46.85 MiB/s written, 17.6% I/O ticks per elapsed time. These are host-wide `/proc/stat` and `/proc/diskstats` deltas, using 512-byte sectors. The device view does not isolate builds.
* In that check, two rows in task `6f715c85`, run `20261229-150851-8ae9`, held leases `eb6a50d6` and `75cd8f30` (`executor.log:321,342,351`). CP-45 PID 17664 used 100 CPU ticks, CP-46 PID 29175 used 9,437, about **0.03 vs 3.12 cores** over 30.20 s. Measured user + system ticks at 100 Hz with unchanged PID start times. CP-45 had 45–46 threads at the endpoints. Its `rows/CP-45/run.trx:1254,1265` spans two process-death cases across this interval. The tests create an isolated schema and wait for a probe barrier (`tests/Antiphon.Tests/Application/ChannelOutboundRecoveryTests.cs:639-644,771-797,1117-1118`). Parent CPU excludes child and Postgres work. The time spent in the wait itself is unknown.

**The lease covers real work outside compilation.** The build command includes implicit restore (`Execution/BuildStep.cs:40-51`). All 176 matching build logs mention restore, 120 contain a restored-project line, including nested work. Example `20261229-122639-a4c2/builds/bin-cut29g-antiphon-tests-invariants/build.log:2,7-8` reports one project restored in 877 ms and 18 of 19 current. Parallel project durations do not yield restore wall. The scheduler hands a successful lease to an immediately runnable first row on confirmation or releases it. The test uses `--no-build` and still occupies a slot. See `Execution/RunScheduler.cs:233-246,594-601,672-694,764-823`. At `20261229-122639-a4c2/executor.log:7-13`, lease `cc9a97ec` was granted 12:28:35.062, carried 12:28:58.764 and released 12:30:05.469. No second wait. The carry includes handoff and receipt work. There is no evidence of a general hold across a second queue wait.

**Safety unresolved.** Compile-only admission would leave the 1,811.4 grouped row-minutes outside this control, including simultaneous test hosts, children and database work. A lighter test lease has no demonstrated safe weight here. The November capacity incident documented 340 GB of mirrors and 141 GB under /tmp (`docs/investigations/2026-11-08-server2-work-volume-full.md:8-25`). The November 13 incident could not distinguish I/O saturation from other delays (`docs/investigations/2026-11-13-server2-input-timeout-debug.md:53,75-81` at `37087a2eab5ddd6d43f2ef917e9c56806006a8a5`). No evidence here establishes safe additional concurrency. Resolving that requires time-aligned broker events, host CPU, memory, I/O latency and per-lease process-tree and shared-service measurements across peaks. See also `docs/testing-and-build.md:1994-2007`.

## What was actually built twice

**No per-row output directory.** All 1,128 timed build outputs end in the project’s native `/bin/`. The receipt label can look like a directory. Each grouped run aliases builds by normalized project and repeat. We found zero second successful builds of one project within a run, 522 grouped hosts marked `build=reused`, and 73 standalone replays. The 522 still waited 690.8 min in aggregate. This supersedes the older observation at `docs/investigations/2026-11-30-dev-loop-speed.md:12`. See `Execution/RunScheduler.cs:925-951`, `Execution/BuildStep.cs:3-6,20-37` and `docs/testing-and-build.md:1146-1160`.

Across runs, order the 1,116 successful grouped producers by source end time. Count each later occurrence of the same key once. The minutes below belong to those later occurrences. The populations are nested.

| Match | Later builds | Build min | Queue min |
|---|---:|---:|---:|
| Same worktree root, commit and project | 106 | 84.1 | 89.7 |
| Also same analyzer state and source mode | 79 | 48.3 | 74.2 |
| Also same recorded source fingerprint and repeat | 78 | 46.1 | 73.9 |

Of the 78, Review accounts for 38 (30.2 build-min), Code 18, Custom 16, Debug 4 and Merge 2. Twenty-three were `Antiphon.Tests` (27.1 min). In contrast, **all** 184 timed builds of this project used 624.2 min, median 197.3 s vs 25.1 s for the other 944. The observed on/off mixes differ. They do not measure the causal cost of analyzers.

* **Solution → invariants → cut.** Task `24b34eb4`, `ws-26-d14`, pin `7b23b992d42791d411a4929743619b454eb394c3`. In `.antiphon/cut29g/evidence/build-logs/solution.log:3,245,396,580-581` the solution emitted both assemblies, waited 68 s and held 53 s. The subsequent strict `20261229-120659-f97f/report.md:8,11` built Tests in 31.19 s and Invariants in 19.74 s. Tests built again at `122118-e4a4` (30.46 s) and `131944-9b40` (28.67 s). Invariants built again at `122639-a4c2` (20.28 s) and `133501-8887` (17.17 s). These are producer invocations. There is no compiler invocation count for each project. Ordinary solution output alone supplies no checkpoint stamp (`docs/orchestration-loop.md:807-814`).
* **Why the extra waits are not all recoverable.** At `20261229-131944-9b40/report.md:7-11`, the invariants row has 261 s row wait and 408 s combined wait. The build waited 147 s and carried to the subset row (`executor.log:9-10,21-22`). A test still needs admission when the build is absent. Skipping that producer would not automatically save 147 s, much less 408 s.
* **Proof limits.** `Execution/AnalyzerPolicy.cs:4-10,24-38` distinguishes the inner-loop default and full checks. `Execution/RowCommand.cs:157-179,292-300` allows a default-off replay to recognize an analyzer-on producer and checks qualifying replays. An explicit analyzer requirement remains significant. Task `3d93667a` changed repeat 1 to 10 between `20261229-033058-da6f` and `20261229-034548-117c`, changing build properties. `Evidence/SourceRunGuard.cs:69-99,111-155` binds root, project, source state, commit, fingerprint, exact properties and entry assemblies in the build record under `obj/`. `Execution/RunScheduler.cs:529-554,609-638` invalidates that record before building and writes it after success. `Execution/WorktreeOutputLock.cs:4-9` covers checkpoint writers and readers. External writers are unsupported. Retained reports alone cannot prove the full intervening output history or as-of stamp equality. No proven cache-hit rate follows from these 78 candidates.

## Decision evidence

### Existing work

The checkout had no `bin-launcher/antiphon-scripts/current`. Calling the launcher would build it (`scripts/antiphon:82-100`). I used the same authenticated board search GETs, including archived cards, following all pages to `truncated=false` and no next token (`scripts/lib/Antiphon.Nightly/CardCli.cs:647,1199-1208`, `docs/ops-http.md:692-705`). Antiphon board `8988ca03-7414-47ad-b0b6-51556c701703` returned 58 for `build slot`, 552 for `checkpoint`, 11 for `warm build`. Counts overlap.

The board lists CARD-1489 and 1493 (throughput and reuse) and 2378 (stable warm output) as Done. CARD-1348 (compile-only), 2117 (resource budgets), 1893 (history), 1629 and 2151 (same-SHA reuse), 2050, 2054 and 2085 (cache work) were in Review. CARD-2054 describes a parked cache review. CARD-1628 (worktree per slot) was Backlog. Board state alone establishes neither rollout nor safe capacity. The live 405 matters more for evidence availability than CARD-1489's status.

### Ranked opportunities for the caller

**Estimated minutes per comparable day if 10% of each measured cost were removed**, holding workload fixed. This common sensitivity ranks the size of the opportunity. It is not a prediction, and no positive saving has been verified. The first row measures elapsed run delay, the others measure work across drivers. They overlap and cannot be added. Effort and risk are judgment calls. A decision about admission depends on resolving the evidence gaps above.

| Decision area | Min/day at 10% | Effort and risk | Rule touched | How to judge it on a matched workload |
|---|---:|---|---|---|
| Queueing while a whole run is stalled | 86.3 from 862.7 | High, high risk of I/O contention or starvation | CARD-0589, 1348, 2117, host budget and memory floor | Admission-only and p95 task wall, throughput, 4/4 time, disk latency, iowait and memory floor events |
| Cost of an Antiphon.Tests build | 62.4 from 624.2 | High, medium risk of lost build evidence | CARD-1629, 2378, native output and analyzer policy | Build seconds by SHA change and analyzer state, restore and compiler spans, same diagnostics |
| Long case windows, 134 hosts at least two minutes each | 57.6 from 576.4 | Medium to high, medium risk of changing coverage or isolation | Performance R1–R4 and Final scope | Same executed identities and outcomes, fixture and child spans, case-window p50/p95 |
| Host startup and teardown | 48.5 from 485.2 | Medium, medium risk of fixture leakage | R3–R4, CARD-0885, per-row evidence | Startup and end by project and filter, host count, roster, leaked children |
| Existing same-source replay candidates | 4.6 from at most 46.1 | Medium to high, high risk of stale proof | CARD-2151, strict Merge and cut custody | Verified stamp matches at use, refused matches, producer minutes and actual row requeue |

Among the long windows, `PhoneHomeRollingRunnerTests` led the slow-class list on 21 rows with 83.8 case-window minutes combined. This ranks rows for investigation. Parallel class durations are not exclusive wall time. At the other end, 862 hosts with at most 15 seconds of tests spent 60.4 min testing and 164.0 min starting and ending. A short filter can still carry high fixed cost.

**Poor bets from this sample.** A per-row folder migration would repeat existing work. Across-worktree reuse would enlarge the custody problem. Blanket analyzer removal would lose required checks and the raw averages are confounded. Treating all 2,377.9 summed waits as recoverable, charging a full 15 s poll gap per grant, lowering the floor or counting every test as light has no support here. No estimate warrants weakening the Merge scans, replaying proof from another candidate or skipping required rows (`docs/orchestration-loop.md:725-729,802-814,3675-3689`).

### Not done, noted

The decision between reducing demand and changing admission remains open. No fix was designed or trialed.

## How to reproduce the counts

1. Query `GET /api/agent-tasks` for project `d4ea7ae9-e769-474b-95b9-aa25fbc1303f` with `unscoped=include&since=2026-12-27T16:00:00Z`. Select server2 tasks created before cutoff, completion absent or at/after the start, session present and dispatch before cutoff. The lookback can miss earlier long-running or reopened tasks. Use the task ID prefix in the ledger. One resumed task, `24b34eb4`, reported Working with an earlier completion timestamp. Its later receipts are included, its lifecycle duration excluded.
2. Read top-level `report.json` and `report.md` under `/work/worktrees/*/.antiphon/checkpoints/*` and `/work/retained/<task UUID without hyphens>/<generation>/.antiphon/checkpoints/*`. Include the nested `af9fe4c6-cp12-retry` and two alternate results roots, `land-11b306fd/.antiphon/landing-11b306fd/checkpoints` and `ws-25-d12/.antiphon/old-test-cards-bcca02a0/pipe-runs`. Attribute by request owner, retained task directory or retry parent. Use embedded times. Exclude project summaries and deduplicate by run ID, preferring live evidence. Four copies overlap. Whole reports split 27 live and 336 retained. Paths rotate when a task settles.
3. For each run, sum grant waits on builds and rows separately. Ignore 1,674 unused definitions. Count each timed producer once. Use populated row timing fields and `executedSeconds` independently. The Markdown has 1,696 PHASES and 1,646 CHECKPOINT-TIMING lines. The first matching row in report order gets the producer charge once, even if another row carried the lease (`CheckpointApp.cs:785-795`, `Report/ReportWriter.cs:30-41`). Adding those charges again to producer fields would double count. Source paths beginning with `Execution/`, `Evidence/`, `Slots/`, `Report/` and `CheckpointApp.cs` are relative to `tools/Antiphon.Checkpoints/`.
4. For the two earlier starts, approximate each execution interval as ending at `source.end.observedAtUtc` with length `executedSeconds`, preceded by `waitedSeconds`. Clip at 15:58 and omit phase splits on truncated rows. For the three later finishes use `state.history.jsonl` with `startedAt + budgetWallSeconds` before cutoff, then match timestamped `executor.log` events by lease UUID through cutoff. A carry continues the original grant. Whole-run summations require no inferred placement of rows.
5. Read `GET /api/sessions/{agentSessionId}/transcript?since=0` for the 170 sessions. Filter ToolResult events by time and extract only wrapper-form `BUILD SLOT granted lease=… waited=…` and `released lease=… held=…`. Match by UUID, first observation per side, earliest task for repeated displays. Supplement the 718 transcript IDs from 196 local wrapper logs under worktree `.antiphon` (in-window mtime, log or text, under 10 MiB, outside checkpoints, excluding historical c959 fixtures). This adds 114 unique IDs. Checkpoint labels have a different format (`Slots/BuildSlotClient.cs:279,457`, `scripts/lib/Antiphon.Nightly/BuildSlot.cs:708,785`). Delayed displays, clipped output, retired logs and boundary rounding limit attribution. All summaries here are measurements of available records, not an audit of every command on server2.
6. Read the shared broker and the history and series endpoints in `docs/ops-http.md:169,242,1465-1475,1509-1524`. The short series and spool are rolling samples. Percentiles here use nearest rank. Raw logs, receipts and transcript content remain outside Git.

## Reports over 30 minutes

These are the 20 whole runs above the R1 threshold in `docs/test-performance-standards.md:10-15`. The orchestrator owns Debug dispatch. No reruns or delegates were started. Each run's `report.json` holds the selected IDs and filters, including any rows that did not execute. All ran on server2 Linux. Per-run resource histories remain unknown outside the samples above.

| Task | Run | Source SHA | Listed rows | Wall min | Alone min | Exit |
|---|---|---|---:|---:|---:|---:|
| 1ef2d98c | 20261228-162815-8461 | `b0585693c989be99ba868c01a4202defdeb3f531` | 2 | 34.6 | 0.6 | 5 |
| 0967df8a | 20261228-184132-4c02 | `7dff18083373a2f76ab6b3f108daba39f4a01daf` | 40 | 55.8 | 23.8 | 0 |
| 844fcf69 | 20261228-185201-095a | `ec3acb6b31b45280b328acf93037bd92314924cd` | 15 | 34.6 | 6.7 | 0 |
| 0864def4 | 20261228-185550-2889 | `5931c50895bfe66676a84026e975365ee8928f6c` | 15 | 30.6 | 7.3 | 1 |
| 7847acd0 | 20261228-224733-9d35 | `da3bc3e5b5608e7db75595c1bd32349756c6d33e` | 40 | 48.3 | 18.5 | 0 |
| dda07eaa | 20261228-230954-d75e | `57ad53ffdef0d4adf00f429c38e040aef3e98bc5` | 19 | 31.9 | 3.4 | 2 |
| fb1a7181 | 20261229-015514-0fad | `bb7ebaf92901327b5f8ef117b6b6f06d40130f85` | 15 | 31.0 | 4.5 | 2 |
| 08eac14b | 20261229-045437-bffb | `67c1376453b45f80749752748ea2569af9ecd5cf` | 10 | 58.4 | 30.5 | 0 |
| 5b13245b | 20261229-045601-16e9 | `6d5313dd4f1af98cea402f05b48876ead393042f` | 15 | 30.4 | 9.4 | 0 |
| 472dc156 | 20261229-061404-5606 | `4af05612ef3bbdf008421217dd2efb76991063d9` | 35 | 63.3 | 15.9 | 2 |
| 0f0498b7 | 20261229-062332-82ec | `35793d94b4999d43a3aa703b12fb99535d7b82fc` | 18 | 42.4 | 19.6 | 0 |
| a1a52943 | 20261229-082010-9836 | `33510c755160dee266c60f9209401d84f103941f` | 24 | 33.8 | 5.8 | 0 |
| 85e50ca4 | 20261229-082238-7e7e | `07b13e5cdc9d8c17790f625b2bb4604bf88d1ce3` | 36 | 51.7 | 8.9 | 2 |
| 9fe2c5dc | 20261229-090013-4944 | `3981c5871fe16f2f9859e145ffb10b338b85d9b3` | 20 | 33.1 | 11.6 | 1 |
| a80b0f1b | 20261229-091339-8670 | `3981c5871fe16f2f9859e145ffb10b338b85d9b3` | 46 | 33.2 | 3.2 | 130 |
| a80b0f1b | 20261229-100757-b47e | `ae8ff0ffa105d7698c76f6f85059d0aead89654c` | 46 | 45.0 | 14.2 | 1 |
| 24b34eb4 | 20261229-122639-a4c2 | `7b23b992d42791d411a4929743619b454eb394c3` | 20 | 51.9 | 38.0 | 0 |
| 11b306fd | 20261229-123017-b3f1 | `4685aadd661d012ddd99fdc341a1be5f29f2f587` | 23 | 61.2 | 36.0 | 0 |
| 22337732 | 20261229-133340-d705 | `590cf4136afca7251b50069f83bf991e53cbebef` | 16 | 45.8 | 4.2 | 1 |
| 24b34eb4 | 20261229-133501-8887 | `7b23b992d42791d411a4929743619b454eb394c3` | 46 | 41.3 | 12.9 | 130 |

## Per-task ledger

Ordered by dispatch. Times are minutes rounded independently. **Task** is dispatch to completion only for the 155 successful tasks fully inside the window. **Runs** and **Wall** cover whole checkpoint reports only. **Wait** sums grant waits. **Alone** is the subset of run wall spent waiting with no active work. **Start**, **Tests** and **End** are host phases. **WQ** and **WH** are additional wrapper waits and holds. **Repeat** counts later producers matching all recorded criteria above. A dash means no qualifying observation or candidate. A zero duration is observed or rounded. The five boundary runs are listed separately above.

| Task ID | Role | Task | Runs | Wall | Wait | Alone | Build | Start | Tests | End | WQ | WH | Repeat |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| f5541d03 | Code | — | 10 | 25.0 | 9.9 | — | — | 3.2 | 8.9 | 1.1 | 6.1 | 3.6 | — |
| 85554b52 | Code | — | 0 | — | — | — | — | — | — | — | 0.9 | 0.7 | — |
| 1f358b7f | Review | — | 0 | — | — | — | — | — | — | — | 3.2 | 6.9 | — |
| 7fe7edaf | Review | — | 0 | — | — | — | — | — | — | — | 1.6 | 1.2 | — |
| 1ef2d98c | Code | — | 12 | 181.0 | 73.3 | 38.1 | 28.0 | 9.2 | 63.1 | 4.6 | 3.6 | 19.3 | — |
| 9514c28f | Debug | — | 0 | — | — | — | — | — | — | — | 17.2 | 24.6 | — |
| ee1e9a84 | Debug | 9.0 | 0 | — | — | — | — | — | — | — | 1.2 | 0.5 | — |
| 44354120 | Custom | 37.7 | 0 | — | — | — | — | — | — | — | 3.5 | 29.1 | — |
| 9b37f1a7 | Review | 29.3 | 1 | 25.4 | 22.2 | 9.6 | 11.2 | 1.1 | 2.8 | 0.2 | — | 0.1 | — |
| bcca02a0 | Investigate | 40.3 | 1 | 2.6 | 1.3 | 1.3 | — | — | — | — | 44.8 | 41.4 | — |
| a1f4b409 | Review | 74.8 | 3 | 51.2 | 65.6 | 15.3 | 12.1 | 7.3 | 16.3 | 2.4 | 0.0 | — | 6 |
| 2e5f72cb | Custom | 41.7 | 1 | 1.9 | 0.0 | 0.0 | 0.8 | 0.3 | 0.3 | 0.1 | 14.6 | 4.2 | — |
| e97c184b | Review | 111.7 | 3 | 27.4 | 15.1 | 6.3 | 2.9 | 2.0 | 13.7 | 1.0 | 28.3 | 8.7 | 2 |
| 48fd2874 | Code | 105.6 | 0 | — | — | — | — | — | — | — | 2.4 | 4.1 | — |
| 48dc608f | Review | 13.8 | 0 | — | — | — | — | — | — | — | 0.0 | 7.6 | — |
| 1f851776 | Code | 64.5 | 4 | 52.7 | 46.4 | 6.3 | 13.3 | 2.2 | 42.3 | 0.5 | — | — | — |
| 0967df8a | Custom | 117.2 | 2 | 76.5 | 78.2 | 27.3 | 9.6 | 7.7 | 29.4 | 2.2 | 5.9 | 14.3 | 2 |
| 2aecff70 | Custom | 26.9 | 2 | 15.7 | 12.3 | 7.3 | 4.5 | 1.8 | 0.8 | 0.1 | — | — | — |
| 0864def4 | Code | 76.0 | 4 | 55.6 | 38.6 | 12.4 | 16.4 | 7.3 | 17.0 | 2.3 | 0.0 | 5.3 | — |
| 844fcf69 | Review | 47.5 | 2 | 40.8 | 45.5 | 10.4 | 8.1 | 1.7 | 26.0 | 0.4 | — | — | 1 |
| 42fc54d5 | Debug | 55.5 | 0 | — | — | — | — | — | — | — | 10.8 | 33.3 | — |
| 5cf4b55c | Review | 20.5 | 0 | — | — | — | — | — | — | — | 9.8 | 11.1 | — |
| 15751ca0 | Debug | 36.0 | 0 | — | — | — | — | — | — | — | 3.6 | 20.0 | — |
| ab297245 | Review | 23.2 | 0 | — | — | — | — | — | — | — | 6.8 | 6.1 | — |
| 34f0b666 | Review | 14.2 | 0 | — | — | — | — | — | — | — | 0.9 | 7.6 | — |
| 43241c4c | Review | 23.9 | 0 | — | — | — | — | — | — | — | 9.5 | 17.8 | — |
| 2d9f807b | Review | 50.9 | 0 | — | — | — | — | — | — | — | 3.8 | 8.3 | — |
| 905b4f88 | Review | 47.9 | 1 | 26.6 | 19.3 | 3.1 | 8.2 | 5.8 | 11.6 | 2.7 | 1.5 | 4.3 | 1 |
| e5fb53bd | Code | 25.1 | 5 | 18.4 | 1.5 | 1.2 | 12.1 | 1.8 | 2.8 | 0.4 | — | — | — |
| b6611d34 | Code | 45.2 | 2 | 33.2 | 12.0 | 11.9 | 11.0 | 2.4 | 5.5 | 1.1 | 0.0 | 3.5 | — |
| 9810029d | Review | 30.5 | 0 | — | — | — | — | — | — | — | — | 5.0 | — |
| cf1257d6 | Code | 42.9 | 5 | 32.8 | 2.6 | 2.6 | 12.1 | 2.2 | 12.4 | 1.2 | — | — | — |
| d1b6425d | Review | 16.0 | 0 | — | — | — | — | — | — | — | 1.8 | 4.2 | — |
| 94f8eb8a | Debug | 19.9 | 0 | — | — | — | — | — | — | — | 0.4 | 8.9 | — |
| 706fd031 | Code | 22.2 | 0 | — | — | — | — | — | — | — | — | — | — |
| 4ecff9ab | Review | 19.5 | 0 | — | — | — | — | — | — | — | 1.7 | 7.3 | — |
| 0564e3d4 | Custom | 4.5 | 0 | — | — | — | — | — | — | — | — | — | — |
| 4b84ebee | Code | 26.5 | 3 | 16.5 | 0.6 | 0.5 | 12.3 | 0.8 | 1.4 | 0.3 | 0.0 | 4.0 | — |
| f33bde21 | Review | 12.6 | 1 | 7.6 | 2.8 | 0.0 | 5.3 | 1.4 | 2.3 | 0.4 | 1.6 | 0.3 | — |
| 31e6d0e4 | Review | 24.1 | 0 | — | — | — | — | — | — | — | 3.4 | 12.1 | — |
| c581caad | Review | 29.1 | 0 | — | — | — | — | — | — | — | 0.0 | 12.7 | — |
| 013f0b26 | Code | 67.5 | 4 | 45.8 | 47.8 | 16.4 | 17.0 | 3.2 | 8.2 | 1.2 | — | — | — |
| a94c3931 | Code | 52.0 | 2 | 32.9 | 22.0 | 6.8 | 12.0 | 3.3 | 14.1 | 1.6 | 1.3 | 6.7 | — |
| 69760feb | Review | 32.5 | 0 | — | — | — | — | — | — | — | 2.9 | 5.6 | — |
| f71ac23d | Code | 84.9 | 5 | 69.6 | 60.7 | 12.2 | 15.4 | 11.7 | 30.6 | 4.2 | 2.0 | 5.4 | 7 |
| 4327b71b | Investigate | — | 0 | — | — | — | — | — | — | — | 1.8 | 4.4 | — |
| 05017f57 | Investigate | — | 0 | — | — | — | — | — | — | — | — | — | — |
| e3a4aa6f | Custom | 35.6 | 1 | 2.3 | 0.2 | 0.2 | 0.9 | 0.3 | 0.4 | 0.1 | 7.4 | 4.0 | — |
| 7847acd0 | Custom | 95.6 | 2 | 66.7 | 60.7 | 18.7 | 10.0 | 8.0 | 33.4 | 2.8 | 5.7 | 15.4 | — |
| b27e0b31 | Custom | 24.3 | 2 | 14.8 | 9.1 | 4.8 | 6.1 | 1.7 | 0.9 | 0.2 | — | — | — |
| 848c5a11 | Code | 81.5 | 7 | 55.2 | 35.8 | 14.7 | 26.8 | 3.2 | 10.1 | 0.4 | — | — | — |
| 04c596f6 | Review | 31.0 | 1 | 21.4 | 23.0 | 3.2 | 8.3 | 2.4 | 8.6 | 1.2 | 0.3 | 4.8 | — |
| d48eb581 | Review | — | 0 | — | — | — | — | — | — | — | 22.1 | 27.7 | — |
| 0f8a3788 | Investigate | 14.9 | 0 | — | — | — | — | — | — | — | 2.1 | 6.1 | — |
| cfda2a93 | Code | 36.2 | 0 | — | — | — | — | — | — | — | — | — | — |
| 04fc1737 | Code | 41.8 | 3 | 29.2 | 2.3 | 2.3 | 7.4 | 1.9 | 4.6 | 0.7 | — | — | — |
| dda07eaa | Review | 84.6 | 3 | 59.6 | 33.7 | 5.8 | 16.0 | 14.7 | 36.1 | 5.8 | 0.0 | — | 9 |
| 04c1c307 | Investigate | 20.8 | 0 | — | — | — | — | — | — | — | 5.3 | 10.6 | — |
| a18bbc7b | Review | 27.5 | 0 | — | — | — | — | — | — | — | 0.4 | 0.6 | — |
| ea2337b2 | Review | 30.1 | 1 | 15.4 | 15.4 | 3.4 | 7.6 | 1.5 | 3.5 | 0.2 | 7.7 | 5.3 | — |
| 99c4d5ba | Review | 27.7 | 0 | — | — | — | — | — | — | — | 5.2 | 9.3 | — |
| afbfd7cf | Code | 54.8 | 5 | 34.4 | 17.4 | 4.1 | 15.4 | 7.2 | 11.1 | 3.4 | — | — | 1 |
| af9fe4c6 | Code | 28.6 | 4 | 13.5 | 3.3 | 2.5 | 6.7 | 1.4 | 4.1 | 0.2 | 0.0 | 0.3 | — |
| 2f2b162a | Code | 37.3 | 4 | 15.9 | 7.8 | 3.7 | 6.8 | 1.0 | 5.5 | 0.2 | — | — | — |
| 93a2c4e8 | Code | 35.7 | 2 | 19.3 | 10.9 | 1.9 | 11.4 | 2.0 | 5.6 | 0.7 | 0.5 | 2.9 | — |
| 0bf461a4 | Review | 27.0 | 2 | 20.2 | 10.3 | 3.0 | 11.1 | 2.2 | 5.4 | 0.3 | — | 1.7 | 9 |
| 525381e9 | Code | 46.2 | 4 | 27.8 | 8.6 | 8.6 | 13.3 | 0.9 | 2.6 | 0.1 | — | — | — |
| 0e36e1c4 | Investigate | 16.0 | 0 | — | — | — | — | — | — | — | 16.4 | 2.5 | — |
| e99c8568 | Test | 20.9 | 0 | — | — | — | — | — | — | — | 0.4 | 17.5 | — |
| 4add599a | Review | 24.5 | 1 | 12.6 | 6.4 | 1.7 | 7.9 | 0.5 | 2.4 | 0.1 | 0.0 | 0.8 | — |
| f5b448f7 | Review | 36.2 | 0 | — | — | — | — | — | — | — | — | 18.4 | — |
| 232ba4a6 | Review | 26.1 | 1 | 13.0 | 8.3 | 1.5 | 4.4 | 3.0 | 5.7 | 1.4 | 6.2 | 1.8 | — |
| 1e4a8261 | Review | 33.5 | 0 | — | — | — | — | — | — | — | 6.1 | 0.3 | — |
| d482b8ae | Code | 28.6 | 4 | 14.1 | 1.1 | 0.2 | 10.5 | 1.2 | 1.6 | 0.2 | — | — | — |
| e40b88ab | Code | 54.8 | 4 | 32.2 | 20.6 | 7.7 | 16.7 | 2.3 | 7.9 | 0.6 | — | — | — |
| 7f86c72f | Review | 29.1 | 1 | 12.2 | 5.6 | 1.2 | 8.4 | 1.2 | 4.5 | 0.2 | 1.1 | 4.7 | — |
| fb1a7181 | Code | 83.6 | 17 | 64.2 | 37.1 | 5.6 | 21.9 | 9.1 | 24.7 | 3.9 | — | — | — |
| 88b3c869 | Code | 47.9 | 2 | 32.0 | 20.1 | 10.4 | 14.4 | 2.0 | 4.4 | 0.5 | 0.1 | 2.7 | — |
| 79e9f3d9 | Code | 44.6 | 2 | 22.8 | 14.9 | 6.1 | 12.3 | 1.2 | 2.2 | 0.1 | 1.1 | 2.5 | — |
| d3371840 | Review | 25.2 | 1 | 12.6 | 6.9 | 2.8 | 7.0 | 0.6 | 1.5 | 0.1 | 1.7 | 1.1 | — |
| 978f50b3 | Investigate | 26.5 | 0 | — | — | — | — | — | — | — | 24.1 | 21.9 | — |
| dd04e3da | Code | 45.9 | 5 | 22.1 | 3.9 | 3.0 | 12.3 | 2.6 | 5.1 | 0.4 | 0.1 | 0.0 | — |
| 628bb23b | Review | 17.1 | 1 | 8.3 | 5.2 | 0.6 | 4.4 | 0.9 | 3.6 | 0.2 | 3.7 | 1.4 | 3 |
| 8fe3eff3 | Review | 18.9 | 1 | 12.1 | 6.4 | 0.9 | 8.3 | 1.2 | 2.1 | 0.2 | — | 1.4 | — |
| 999ca19a | Review | 30.5 | 0 | — | — | — | — | — | — | — | 0.3 | 8.9 | — |
| b4d2c27a | Code | 38.8 | 5 | 17.2 | 2.9 | 0.4 | 11.0 | 3.1 | 8.7 | 1.1 | — | — | — |
| 64c70196 | Debug | 18.9 | 0 | — | — | — | — | — | — | — | 0.1 | 3.1 | — |
| db751eea | Code | 44.0 | 3 | 26.5 | 12.1 | 9.0 | 12.8 | 1.6 | 5.8 | 0.3 | 5.9 | 0.4 | — |
| 8d45861f | Review | 45.3 | 1 | 29.2 | 32.5 | 5.1 | 8.9 | 5.2 | 13.5 | 2.1 | 0.0 | 20.6 | — |
| 36cfe093 | Investigate | 17.0 | 0 | — | — | — | — | — | — | — | 2.1 | 10.6 | — |
| 3d93667a | Review | 36.9 | 2 | 18.2 | 12.6 | 4.8 | 7.6 | 1.6 | 3.7 | 0.6 | 4.5 | 15.4 | — |
| e088f3b5 | Code | 76.6 | 5 | 54.3 | 28.6 | 5.4 | 29.3 | 5.9 | 18.0 | 2.2 | — | — | — |
| 24d0db54 | Review | 41.6 | 2 | 33.9 | 14.4 | 5.4 | 9.9 | 2.4 | 8.2 | 0.6 | 0.2 | 0.2 | — |
| cb2ec08f | Code | 67.0 | 3 | 22.9 | 2.9 | 2.9 | 8.2 | 1.4 | 7.8 | 0.4 | 0.3 | 0.7 | — |
| cabb47d5 | Review | 32.6 | 1 | 13.2 | 5.8 | 1.0 | 6.6 | 1.1 | 4.2 | 0.2 | 7.1 | 3.3 | — |
| 54d30653 | Code | 57.2 | 3 | 30.3 | 15.3 | 3.8 | 18.3 | 1.8 | 5.1 | 0.6 | — | — | — |
| 87f76ca2 | Investigate | 20.8 | 0 | — | — | — | — | — | — | — | 12.7 | 6.4 | — |
| 9b525328 | Code | 119.2 | 7 | 91.4 | 52.0 | 19.4 | 30.1 | 12.1 | 28.3 | 5.9 | — | — | 9 |
| 9c990263 | Debug | 41.9 | 0 | — | — | — | — | — | — | — | 16.9 | 36.1 | — |
| 26587cd5 | Code | 77.0 | 12 | 73.6 | 26.6 | 15.0 | 13.7 | 2.4 | 16.0 | 0.5 | 9.0 | 0.8 | — |
| 5b13245b | Review | 50.4 | 2 | 40.3 | 60.2 | 10.6 | 9.8 | 5.8 | 16.6 | 1.9 | 3.2 | 0.3 | 2 |
| 08eac14b | Review | 86.1 | 1 | 58.4 | 30.4 | 30.5 | 8.8 | 1.7 | 14.9 | 0.8 | 2.5 | 18.5 | — |
| 44b8480a | Review | 45.2 | 1 | 18.5 | 20.6 | 6.6 | 8.1 | 1.1 | 3.1 | 0.2 | 5.3 | 9.4 | — |
| 029f0b3e | Review | 20.3 | 0 | — | — | — | — | — | — | — | 2.0 | 13.5 | — |
| f0f4091b | Debug | 27.8 | 0 | — | — | — | — | — | — | — | 1.2 | 22.7 | — |
| 472dc156 | Code | 121.3 | 5 | 97.8 | 105.9 | 18.2 | 30.4 | 16.4 | 37.4 | 5.9 | — | — | — |
| 12b18a30 | Review | 52.8 | 2 | 13.0 | 2.5 | 0.5 | 5.5 | 0.8 | 5.7 | 0.1 | 17.0 | 15.0 | — |
| ea8754a6 | Code | 86.4 | 7 | 70.8 | 66.5 | 19.5 | 24.7 | 6.9 | 17.7 | 2.6 | — | — | — |
| 3c5ca6e1 | Review | 22.1 | 0 | — | — | — | — | — | — | — | 1.4 | 2.3 | — |
| 0f0498b7 | Review | 59.8 | 2 | 54.3 | 47.6 | 20.3 | 9.9 | 6.2 | 16.0 | 2.4 | 13.3 | 22.6 | — |
| 480ff248 | Code | 69.7 | 5 | 46.3 | 13.9 | 14.0 | 9.7 | 1.2 | 16.2 | 0.2 | — | — | — |
| 2176e03c | Code | 32.3 | 3 | 23.6 | 13.2 | 12.5 | 8.4 | 0.6 | 0.9 | 0.1 | — | — | — |
| 6f3d5345 | Review | 17.3 | 0 | — | — | — | — | — | — | — | — | 4.8 | — |
| 31ea2ff7 | Review | 31.7 | 0 | — | — | — | — | — | — | — | — | 7.6 | — |
| db57113b | Review | 26.9 | 1 | 4.1 | 0.8 | 0.2 | 1.6 | 0.3 | 1.2 | 0.0 | — | 0.4 | — |
| 36e3e828 | Code | 49.5 | 5 | 37.2 | 20.8 | 3.2 | 13.4 | 6.6 | 16.1 | 3.5 | — | — | 1 |
| 49ea0a69 | Custom | 36.7 | 1 | 3.0 | 1.0 | 1.0 | 0.8 | 0.3 | 0.5 | 0.1 | 6.6 | 6.6 | — |
| 38a3b909 | Review | 30.0 | 1 | 23.5 | 22.1 | 0.5 | 10.5 | 3.2 | 10.4 | 1.6 | 2.4 | 3.6 | — |
| 5fdbdd87 | Review | 22.5 | 1 | 10.5 | 3.7 | 1.0 | 4.0 | 1.4 | 4.5 | 0.3 | 3.9 | — | — |
| a80b0f1b | Custom | 179.3 | 6 | 114.7 | 95.4 | 19.2 | 24.7 | 19.7 | 75.2 | 5.8 | 3.2 | 15.8 | 1 |
| 0db52a66 | Custom | 19.2 | 2 | 11.8 | 0.4 | 0.1 | 8.0 | 2.4 | 0.9 | 0.3 | 0.0 | 0.9 | — |
| 85e50ca4 | Code | 139.0 | 38 | 122.3 | 71.5 | 8.9 | 18.6 | 23.6 | 54.7 | 8.8 | — | — | — |
| f38ba52f | Review | 41.9 | 1 | 28.9 | 10.4 | 10.4 | 5.8 | 1.2 | 10.2 | 0.2 | 0.0 | 0.1 | — |
| a1a52943 | Review | 51.1 | 1 | 33.8 | 48.5 | 5.8 | 11.0 | 6.1 | 17.3 | 2.3 | 2.5 | 12.1 | — |
| 8c69e35e | Code | 40.1 | 3 | 24.3 | 15.0 | 11.6 | 8.6 | 0.9 | 1.5 | 0.1 | — | — | — |
| bfff14b2 | Investigate | 12.9 | 0 | — | — | — | — | — | — | — | — | — | — |
| 9fe2c5dc | Debug | 46.8 | 2 | 40.0 | 12.8 | 12.8 | 14.3 | 1.9 | 7.4 | 0.3 | — | — | 2 |
| c0692117 | Code | 51.9 | 3 | 25.3 | 6.0 | 6.0 | 6.5 | 1.2 | 9.9 | 0.2 | 1.5 | 0.7 | — |
| 01e75b5f | Custom | 18.6 | 2 | 12.2 | 7.5 | 4.0 | 4.5 | 1.8 | 0.7 | 0.3 | 0.0 | 1.1 | — |
| 5c122cf0 | Review | 16.1 | 0 | — | — | — | — | — | — | — | 1.7 | 0.1 | — |
| f095d0ea | Code | 32.8 | 3 | 23.1 | 9.3 | 4.2 | 14.7 | 0.9 | 1.4 | 0.2 | — | — | — |
| de67a476 | Code | 37.6 | 2 | 24.2 | 2.9 | 2.9 | 14.3 | 3.1 | 1.9 | 0.8 | — | — | — |
| d919003a | Debug | 20.9 | 2 | 11.3 | 0.8 | 0.8 | 8.9 | 0.3 | 0.8 | 0.0 | 0.4 | 0.2 | — |
| 8f777b00 | Custom | 19.1 | 2 | 8.5 | 3.0 | 1.2 | 3.9 | 1.5 | 0.7 | 0.1 | — | — | — |
| e2704852 | Review | 30.6 | 1 | 23.8 | 5.5 | 5.5 | 6.7 | 1.0 | 9.3 | 0.2 | 2.7 | 5.5 | — |
| e5df3aaa | Review | 25.3 | 0 | — | — | — | — | — | — | — | 0.3 | 2.3 | — |
| d69fb69b | Review | 37.5 | 1 | 10.0 | 5.9 | 1.5 | 5.4 | 1.5 | 1.4 | 0.6 | 8.6 | 23.4 | — |
| f0ec7ee1 | Investigate | 16.5 | 0 | — | — | — | — | — | — | — | 1.1 | 0.3 | — |
| 2104b473 | Review | 27.7 | 1 | 16.0 | 0.0 | 0.0 | 12.8 | 0.3 | 2.7 | 0.1 | 3.4 | 1.3 | — |
| 67c18b7b | Code | 62.6 | 3 | 43.9 | 13.4 | 13.4 | 10.0 | 2.1 | 15.7 | 0.3 | 1.8 | 0.6 | — |
| 3d154aab | Code | 52.4 | 3 | 33.7 | 17.1 | 7.2 | 17.2 | 3.7 | 10.4 | 0.6 | — | — | — |
| 3d83f522 | Code | 39.7 | 3 | 18.1 | 3.5 | 3.5 | 8.3 | 0.9 | 3.7 | 0.1 | 1.5 | 1.6 | — |
| d4a4d88e | Code | 72.1 | 5 | 51.0 | 26.4 | 3.2 | 23.1 | 10.9 | 22.1 | 4.0 | — | — | — |
| a7393e28 | Debug | 37.9 | 0 | — | — | — | — | — | — | — | 6.8 | 17.1 | — |
| 9dbf526d | Debug | 46.0 | 2 | 37.0 | 13.5 | 13.5 | 13.6 | 1.7 | 4.6 | 0.3 | 1.5 | 2.1 | 2 |
| 6810673d | Review | 13.5 | 1 | 4.7 | 6.2 | 1.5 | 0.8 | 0.3 | 2.2 | 0.0 | 0.3 | 0.1 | — |
| 24b34eb4 | Custom | — | 10 | 159.6 | 158.2 | 69.2 | 22.6 | 11.0 | 46.4 | 2.7 | 68.6 | 29.1 | 13 |
| 78526811 | Custom | — | 2 | 16.1 | 10.8 | 5.3 | 7.2 | 1.9 | 0.8 | 0.2 | — | — | — |
| 8707fd21 | Review | 39.8 | 0 | — | — | — | — | — | — | — | — | 5.5 | — |
| cb75a46e | Review | 23.5 | 0 | — | — | — | — | — | — | — | 4.5 | 15.9 | — |
| 10f8c90f | Merge | 123.0 | 0 | — | — | — | — | — | — | — | 45.1 | 43.0 | — |
| 40d8ebbc | Code | 66.0 | 5 | 45.4 | 28.4 | 28.4 | 10.4 | 1.2 | 3.0 | 0.4 | — | — | — |
| 3de82ff6 | Code | 56.6 | 2 | 11.9 | 5.3 | 2.4 | 6.1 | 0.8 | 4.1 | 0.1 | 24.0 | 1.3 | — |
| d7f460a6 | Review | 135.2 | 0 | — | — | — | — | — | — | — | 5.2 | 10.8 | — |
| 11b306fd | Merge | 80.9 | 2 | 64.7 | 79.2 | 37.7 | 12.1 | 2.0 | 10.5 | 0.3 | 4.1 | 1.3 | 2 |
| c915580f | Custom | 27.6 | 2 | 19.0 | 15.2 | 11.8 | 3.3 | 1.8 | 0.7 | 0.4 | — | — | — |
| 4ca50255 | Review | 24.2 | 1 | 18.8 | 17.9 | 9.6 | 5.6 | 0.7 | 3.2 | 0.1 | 3.9 | 0.1 | — |
| 22337732 | Review | 73.2 | 2 | 66.1 | 62.7 | 5.4 | 12.3 | 5.4 | 79.2 | 3.0 | 4.8 | 0.4 | 2 |
| ec39dcfa | Code | 30.6 | 2 | 18.0 | 13.4 | 13.1 | 3.1 | 0.4 | 0.4 | 0.0 | 4.0 | 0.6 | — |
| dffa8615 | Debug | 34.3 | 0 | — | — | — | — | — | — | — | 12.1 | 13.4 | — |
| 98ad6461 | Debug | 32.9 | 0 | — | — | — | — | — | — | — | 10.5 | 5.4 | — |
| d9b87e5d | Review | 22.7 | 2 | 15.5 | 11.1 | 6.8 | 5.4 | 0.8 | 3.4 | 0.2 | — | 0.1 | 3 |
| 6f715c85 | Code | — | 4 | 30.6 | 15.3 | 3.0 | 14.2 | 5.4 | 7.3 | 2.8 | — | — | — |
| 92427f70 | Review | 17.5 | 0 | — | — | — | — | — | — | — | 0.6 | 1.4 | — |
| dcc3fac1 | Debug | 62.4 | 0 | — | — | — | — | — | — | — | 13.2 | 4.5 | — |
| 8d9aea77 | Merge | — | 4 | 25.4 | 8.1 | 8.1 | 10.8 | 0.9 | 3.1 | 0.1 | 12.0 | 10.3 | — |
| b1d7cdaa | Custom | 28.1 | 2 | 15.8 | 8.3 | 4.9 | 7.1 | 1.5 | 0.7 | 0.4 | — | — | — |
| 127a40cc | Code | — | 1 | 4.7 | 1.4 | 1.4 | 2.0 | 0.3 | 0.7 | 0.1 | 1.5 | 3.2 | — |
| 4bbc0468 | Debug | 19.4 | 0 | — | — | — | — | — | — | — | 3.9 | 0.8 | — |
| a3c69c0d | Review | — | 0 | — | — | — | — | — | — | — | 2.2 | 3.6 | — |
| **Total** | | **6724.6** | **363** | **3635.0** | **2377.9** | **862.7** | **1154.4** | **362.7** | **1205.9** | **122.5** | **690.4** | **995.1** | **78** |
