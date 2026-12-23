# CARD-1514 — Windows evidence for the slowest test classes

**Commission one Windows Debug measurement.** Recover the five slowest classes and group watchdog margins from a completed qualification. Measure recorder overhead separately. No further fixture change has a demonstrated Windows saving yet.

## Ground truth

Source `56fd90df1194ccfd379dd20152f9946bd9b34dfd`. The [investigation](../../investigations/2026-12-23-card-1514-investigate-and-speed-up-the-slowest-test-classes.md) links the profiles and receipts. Test paths below are relative to `tests/Antiphon.Tests/`.

| Card assumption | What the code and measurements show |
|---|---|
| The original three classes still dominate Windows. | Persistence took 1,473.78 s against a 52 s estimate. The later full `d47848cc` predates shared Compose setup. [CARD-2082](2026-11-26-card-2082-class-timing.md) reports 370 populated Windows B classes from a subset missing all three. Neither establishes today's top five. |
| Matrix still needs splitting. | [S3](../../investigations/2026-10-23-card-1514-s3-code-evidence.md) cut the same 43 Linux cases from 111.21 to 34.46 s elapsed. Keep `Application/AgentTaskLandCheckpointMatrixTests.cs` on the Git limiter and the two real worker crashes in `AgentTaskLandCheckpointWorkerTests.cs` on the strict limiter. Both 1,560 s entries in `scripts/lib/nightly-class-costs.json` preserve the old bound. |
| Publication needs a faster clock and Persistence needs new setup. | `Application/AgentTaskLandPublicationTests.Delivery.cs` copies the refused-cleanup world. Commit `89fccd6d7818a6d221d5ce01e847f0c7ac054247` reports 12/12 both ways, 234 → 126 Git starts and 57.3 → 42.5 **summed** seconds. Queue-only delay is unknown. `TestHelpers/LandingGitFixture.cs` already shares a template and answers known branch checks. Windows task `24c17555` reduced starts 70 → 60 across five cases while TRX wall rose 68.498 → 83.936 s under different load. |
| Default recording establishes overhead. | [CARD-2103 S1a at its Code tip](https://github.com/michal-ciechan/Antiphon/blob/1769291aa5491992e4627206fe64be757f8c188e/docs/testing-and-build.md#task-phase-timing-card-2103-s1a) records **task** phases on bound checkpoints. It is separate from `tests/Shared/TestTiming.cs`, which needs a phase root and identity. Qualification supplies them, as does `RowRunner.cs` for the main test project. An ON-only export has no OFF baseline. S1a is neither required nor assumed deployed. |
| The old 28-case CP-8 still proves Windows readiness. | [Old repair](2026-10-23-card-1514-windows-timing-repair-plan.md) predates the project split. `Antiphon.Tests.csproj:315` excludes Checkpoints, linked by `tests/Antiphon.Tests.Checkpoints/Antiphon.Tests.Checkpoints.csproj:36`. Today's six classes expand to 33 + 1. `TestHelpers/TestPhaseSummaryTests.cs:364` launches `pwsh` even in the PS51 test. The summary now runs in C#. |

## Decisions

- **D-1. Rank one Windows run by summed native TRX duration** for comparability. Overlapping cases can sum to more than launch wall. Show both. Estimates, mixed attempts and replaying three classes can miss a new leader.
- **D-2. Keep the card's paired wall median and one-sided 95% upper bound strictly below 2%.** Routine recording justifies the operator's target. Contention makes it unreliable as a routine assertion, so preserve the 10% wall and 5% process CPU median guards. Use the [current isolated probe](../../investigations/2026-11-16-why-missed-g138b-testtiming-overhead.md) with its two-second arm floor. Even a pass cannot certify the [October ten-second protocol](2026-10-23-card-1514-test-timing-instrumentation-plan.md#L417-L453), whole-suite overhead or CARD-2103 publication cost.
- **D-3. Recommend one test-only change only if the profile exposes repeated cost.** Changing clocks, concurrency or watchdogs before measurement would obscure the result. Leave cost fitting to CARD-1404.

## Measurement slices

**S1 — Export once, read-only.** Locate the closed run and sibling timing root from task `c200022f`, `2026-12-22-0916-23091e6c` and `timing-23091e6c`, rc pin `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`. This is a **candidate**. It launched [Impact with whole-scope fallback](../../release-gates.md#L132-L143). CARD-2675 records a group 76 failure. Completed failures count towards cost and remain failed. Impact cannot earn Full credit.

Reconcile terminal `summary.json`, selection, exclusions, `dispatch-schedule.json`, discovery, `groups-planned*.json`, `groups-executed.journal/` and `groups-executed.json` by run ID, attempt, SHA, suite, assembly and group. Require full Windows discovery coverage, each eligible native identity once, no carry, missing or timed-out groups, unmatched retries or unexplained skips. Return planned versus actual counts. If incomplete, name the gaps and use the next scheduled Windows Full export after it closes. Never touch a live run, regenerate summaries in place or launch another qualification. S2 is independent.

Read TRX, group `*.timing.json`, `timingChunks`, phase `summary.json`, `tests.csv` and `chunk-*/cases-*.jsonl` per [the timing contract](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514). Take class, duration and outcome from TRX. Join phases only by the unique `C1514_NATIVE` ID in result StdOut within the launch. Never substitute the TRX GUID, name or order. Complete TRX supports ranking even if phase coverage is partial. Flag quality errors, ambiguous joins, drops and missing spans as attribution gaps.

**S2 — Replace CP-8 for this measurement only.** Dispatch with `--platform Windows` and no host pin. Run the table once in a quiet window outside live qualification. Use one clean committed SHA in the assigned worktree. Report any S1/S2 recorder or probe differences. Keep template, snapshot, limiter and phase defaults. No parallel tests or injected stress.

**S3 — Return the evidence.** Use the stored Debug report plus ignored `.antiphon/card-1514/<run-id>/` for the per-case export and paired data. Include the retained location, full IDs, SHA, date, OS/runtime, cache state, host/load, memory, disk and competing builds where observed. No payloads or credentials.

1. Sort by unrounded total descending then ordinal assembly and fully qualified class. Merge split groups within that identity. Give count, outcomes, sum, median, nearest-rank p95, max and interval union per class. Export **every argument case** of the top five plus PersistenceFailure, CheckpointMatrix, CheckpointWorker and Publication even if lower. Include safe identity, method, group, duration, phase times, overlap and remainder. Compare only matched rosters and loads. Keep the [Linux profiles](../../investigations/2026-10-22-card-1514-slow-test-profile.md) separate.
2. Report host wall, applied watchdog and remaining seconds and percentage per launch, worst first. Reconstruct only from pinned `NightlyChunkRunner.cs` and `NightlyWatchdog.ResolveLaunch` inputs. Flag timeouts, unknown margins and watchdogs below about twice comparable p95 for Debug. One run shows observed slack only. Confirm the card goal on the next successful Windows Full.
3. Rank repeated setup, Git/process, polling, DB, filesystem and other observed costs. Show repeat count, isolated cost, overlap, plausible removable seconds and the witness each proposed saving must retain. Bound savings by non-overlapping avoidable time. Use unknown for unsupported limiter, Defender or memory attribution. If one cost merits work, name the file, smallest matched before/after filter and failure assertion for a separate Plan. Otherwise report no supported further saving.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). S1 is one offline pass, provisionally 5–10 min, no build. S2 is **33 min active** plus admission, so commission **Debug** from the outset. S3 adds about 5 min reporting. Preserve timing and route any selection, batch or run over 30 min to Debug with the exact filter, host/load, SHA and run ID. No retry for speed.

| Windows lane | Cost basis and provisional allowance |
|---|---|
| CP-1, Integration/Slow | Windows task `24c17555`, four CPUs granted, wait 0, builds 865/928 s, drivers 102–181 s across three rows. Green run `20261218-190556-e0e1` at `dc9165ba612a861d596b90cfbeadaa7484c35ba0`. [Cold sample](2026-12-18-card-2593-land-git-reads-plan.md#performance-budget) 1,468 s. Allow 16 min build + 3 min driver overhead + 2 min case. [g138b](../../investigations/2026-11-16-why-missed-g138b-testtiming-overhead.md) observed 64.57 s Windows body and 119.18 s loaded Linux fixed driver. |
| CP-2 and CP-3, Integration/Slow then Unit | Reuse CP-1. Per host allow 3 min startup/discovery/finalization and 1 min cases. Allow 30 s DB/host/Git, 10 s tree and 20 s delayed control. For CP-3 allow 1 s per in-process case and 5–10 s per child-bearing case. [B](2026-11-26-card-2082-class-timing.md) measured 6.55 s summed for eight Summary cases. |
| CP-4, Checkpoints Unit | Separate project. [Nine Linux producer + row samples](2026-12-20-card-2647-checkpoint-slot-refusal-reporting-plan.md#performance-budget) gave p95 123.1 s. Historical custody body 2 s in `8f055f87` group 63. Allow 2 min build and 1 min driver including that case. |
| CP-5, native shell | One command, no build. Unmeasured, expect seconds, 1 min minimum estimate. |

No exact Windows row p95 exists. The importer warns at 63 min for CP-1. The command below pins CP-1…5 to **32, 8, 8, 5, 1 min** in ignored YAML, about twice the producer or driver allowances using the CP-4 proxy. CP-1 shares its deadline with its build. CP-4's build has the tool's 15 min minimum. Allow 5 min per slot ([Linux proxy p95 120 s](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds)). Keep method and qualification limits. Use this run and the next two comparable retained observations under CARD-1514 to report n and nearest-rank p95. Recalibrate near twice p95 when supported. No extra runs.

Share PostgreSQL and the migrated template per main host. Within those allowances budget 15 s container/readiness/migration, 2 s per clone/seed and 2 s disposal. CP-2 explicitly tests uncached migration. CP-1/2 each measure host startup, health and shutdown once. Keep the runner isolated. Record admission, build, discovery, body, cleanup, DB, HTTP, process, IO and other spans separately. Missing phases stay unknown.

Expect 20 Git init calls across warmup and pairs, two Git calls in CP-2 and nine dotnet starts in CP-3 (writers, lifecycle, supervisor, summary and native probe) plus four pwsh including the probe child. CP-4 is in-process. CP-5 uses cmd and Windows PowerShell. Count actual descendants separately. Allow about 0.6 s per Windows start without double-counting measured waits. No new CLI fixture, sleep, deadline or clock.

## Existing tests affected

None changed. No migrations, DTOs/routes, operation labels, remote script functions, statement budgets or dependency changes under [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782). Main tests stage `Antiphon.TestTiming.Probe`. Checkpoints links the custody source. No downstream test expansion. Keep `ProcessSpawnLimitTests.C1514_Checkpoint_workers_are_separate_from_the_git_lane`, `Invariants/C1514LandingSplitBudgetTests.cs`, both registration cuts, all 12 C665 queue/recovery cases and both `AgentTaskLandPersistenceFailureTests.C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup` cuts. S1 checks those rosters without launching them again.

## Known issues and activation

Admit owned paths once. Outside replacement is unsupported and can invalidate results. Leave originals untouched. No source edit, mutation, restart, migration, rollout, rc pick, gate credit or watchdog change. Keep the card open on red or inconclusive evidence and return the failing identity and raw evidence.

## Verification design

- **V-1.** Keep `C1514_OVERHEAD`'s `overhead-raw.json` even on failure. In `TestHelpers/TestTimingChokePointTests.cs`, run the exclusive method alone. Setup and host request are separate. Discard only the prescribed warmup. Require nine alternating OFF-first/ON-first pairs with equal repetitions, both reaching 2 s in-process, 4 s repetition ceiling, 180 s collection budget and unchanged 300 s test timeout. OFF overrides the parent. Each arm includes a DB clone/drop, scratch Git and file operations. ON includes case completion and final flush. Save wall, process CPU, allocations, repetitions, records, shard bytes, drops, setup/warm and empty-scope costs.
- **V-2.** For each metric use `(ON − OFF) / OFF`, keep negative values, require positive baselines, finite ratios, complete matching work and zero drops. Report both medians and the wall median's bootstrap upper from `PairedOverheadStatistics.cs` (2,000 resamples, seed 1514, rank 1,900). Record test verdict and D-2 separately. Reject equality. The stored load-32 sample in `PairedOverheadStatisticsTests.cs` passes automation at 6.7031% wall and 1.9698% CPU but fails D-2. Windows `399d76fc` was 27/28 with upper 2.294579%. Neither earns credit. Missing pairs, contention or an upper bound crossing 2% leave the target unproven. Preserve the delayed-recorder rejection. No sampling until green.
- **V-3.** Require 18 Recorder, 1 Lifecycle, 2 Supervisor and 8 Summary results. Keep failure isolation, live writer, stale and ambiguous join controls. `TestHelpers/C1514NativeProbe.cs` must produce nine joined inner rows with durations and group, including two intentional failures. These never increase the outer count. Require custody to reject unknown fields and preserve the gate digest and original summary. CP-5 must parse the remaining launcher under real 5.1 without executing it.

### Checkpoints

Closed Windows Debug list after S2 preparation. Source scan found no suffix collisions. Check all 34 expanded identities against fresh TRX, zero extra, failed or skipped. Preserve raw CHECKPOINT lines, verified build sources, reports, main-project `phase/` and logs under ignored `.antiphon/checkpoints/<run>/`. Save the paired evidence before retirement.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c1514-win/` | win-pairs | `/*/Antiphon.Tests.TestHelpers/TestTimingChokePointTests/C1514T_Overhead` | V-1, V-2 | 1 passed, 0 skipped | 1 | 21 | true |
| CP-2 | S2 | CP-1 | win-controls | `/*/Antiphon.Tests.TestHelpers/TestTimingChokePointTests/(C1514T_DbHostGit*)\|(C1514T_ReadOnlyTree*)\|(C1514T_SlowRecorderExceedsOverhead*)` | V-1, V-2 | 3 passed, 0 skipped | 3 | 4 | true |
| CP-3 | S2 | CP-1 | win-timing | `/*/Antiphon.Tests.TestHelpers/(TestTimingRecorderTests*)\|(TestTimingLifecycleTests*)\|(TestPhaseSupervisorTests*)\|(TestPhaseSummaryTests*)/C1514T_*` | V-3 | 29 passed, 0 skipped | 29 | 4 | true |
| CP-4 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-c1514-custody/` | win-custody | `/*/Antiphon.Tests.Checkpoints/TestPhaseCustodyTests/C1514T_GateAndCustody` | V-3 | 1 passed, 0 skipped | 1 | 3 | true |
| CP-5 | S2 | n/a | win-ps51 | `powershell.exe -NoProfile -NonInteractive -Command $ErrorActionPreference='Stop'; $v=$PSVersionTable.PSVersion; Write-Output $v; if ($v.ToString(2) -ne '5.1') {exit 1}; $t=$e=$null; $null=[System.Management.Automation.Language.Parser]::ParseFile((Convert-Path scripts/release-cut.ps1),[ref]$t,[ref]$e); if ($e.Count) {exit 2}; 'PARSE_OK'` | V-3 | exit 0, version 5.1 and PARSE_OK | n/a | 1 | true |

Use PowerShell 7 and the [checkpoint runner](../../testing-and-build.md#checkpoint-runner-tool-card-0723). Allow twice 33 min active and 10 more minutes for admission. On exit 75 wait on the same run. Report exit 4 as a slot timeout.

```powershell
$plan = 'docs/superpowers/plans/2026-12-23-card-1514-windows-performance-evidence-plan.md'
$manifest = ".antiphon/c1514-windows-$([guid]::NewGuid()).yaml"
scripts\antiphon.cmd checkpoints import --plan $plan --out $manifest
if ($LASTEXITCODE) { throw 'Checkpoint import failed' }
$limits = [Collections.Generic.Queue[int]]::new([int[]](32,8,8,5,1))
$yaml = (Get-Content -Raw -LiteralPath $manifest) -replace '(?m)^  slotWaitMinutes: \d+', '  slotWaitMinutes: 5'
$yaml = $yaml -replace '(?m)^  timeoutMinutes: \d+', { '  timeoutMinutes: ' + $limits.Dequeue() }
Set-Content -LiteralPath $manifest -Value $yaml -NoNewline
scripts\antiphon.cmd checkpoints run $manifest --expected-source-sha (git rev-parse HEAD) --total-timeout 66m --total-timeout-override-reason CARD-1514-double-33min --hard-wall-timeout 76m
```
