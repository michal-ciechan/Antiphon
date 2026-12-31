# Release credit for rc/2026-12-31

Book **10–14 hours for Windows qualification**, plus the cut and preparation. Use fresh **Impact** from the common cut point to the master pin. Every eligible group runs. No previous green, seed or pass is imported. Full can earn the same release credit at essentially the same execution cost. The range rehearsal passed on Linux. This plan authorizes no cut, launch, tag, publication or activation.

**Hold this pin for a likely invariant failure.** The new `WindowsStartPriorityTests.cs:21` adds a raw OS skip. I count eight in `tests/Antiphon.Desktop.Tests` against seven allowed by `tests/Antiphon.Tests.Invariants/PlatformSkipGuardTests.cs:20–23,64–109,144–184`. The other seven are three in AmServiceDeployReadinessTests, two in AppHostWatchdogStateObserverScriptTests, one in DesktopWinAclOsTests and one in RunnerRestartOsTests. This is a source finding. No test ran. Look for `/*/*/PlatformSkipGuardTests/Raw_os_skips_must_not_grow` in the full invariant preflight. On red have the repair owner use the already linked `NativeWindowsGate.Require` for the new test, retain the ceiling, refresh the derived index as needed, land the fix and repeat all pin-bound work on the resulting SHA. A successful selection rehearsal does not clear this gate.

Task e556c877 has no board card. As in the [December 3 rc plan](2026-12-03-card-0000-rc-invariant-incremental-build-plan.md), `card-0000` is a filename placeholder. No implementation changes. Source references below refer to M. Bare C# filenames are under `scripts/lib/Antiphon.Nightly/`.

| Symbol | Git object | Meaning |
| --- | --- | --- |
| B | `886848cee520617220d77cbe670f5cad3fd7d460` | Original cut, merge base, run 0f06bca6 with 39,995 passed and 14 failed per caller |
| P | `47f2f8a085228f6420a13ceeb48d598f82b5ae8f` | rc/2026-12-30 after repairs, v1.20261231.0-rc.1, run 9c8653bc credited per caller |
| M | `f3aa6f987deb7f9f17f0684fc14adc303d7e7258` | Fetched origin/master for this calculation. Proposed candidate ID `rc-2026-12-31-f3aa6f987deb` |
| Worktree | `876e927922f57bb9e2cde318152d6244d6a693ee` | Task base, ten commits behind M. Selector and replay code unchanged. The selectors read an export of M, and replay read M's Git blobs |

## Ground truth

| Possibility or assumption | What this pin requires |
| --- | --- |
| Testing master directly | Only a journalled candidate on the new remote rc line at the exact pin can earn this credit. A master scheduled run earns a different kind. `ReleaseGateCredit.cs:196–211,235–263`, `ReleaseCandidate.cs:231–261`. No new rc ref was present at inspection. |
| A new Full run | Eligible without a baseline. Use Windows, rc profile and trigger, valid ref, candidate ID, matching full SHA, run ID and policy hash, real true coverage, pass and report flags, exit 0. Full launches the roster with fresh invariant evidence. Publication also validates frozen authority, ledger and card readback. The Linux companion remains an owner's gate for Full. `RcIncrementalCut.cs:190–209`, `ReleaseAuthority.cs:999–1016,1068–1113,1328–1337`, [release gates](../../release-gates.md#the-rc-coverage-profile). Missing work is a fresh run and evidence. |
| Fresh Impact P..M | **Refused**. A proper Git ancestor is mandatory in rehearsal and credit. A cherry-pick, identical diff or matching tree cannot change that fact about M. `QualificationReplay.cs:39–45`, `RcImpactCredit.cs:390–405`. The intermediate 142612196f (b3b9724a) is also on the other side of the fork. |
| Fresh Impact B..M | **Accepted in rehearsal**. A fresh range needs a real base commit, exact uncapped JSON and no history. Impact returns before the Full baseline receipt reader. The old red result disqualifies that run from green, with no effect on using B as a diff endpoint. `ReleaseSelectionAttempt.cs:134–143,222–261`, `RcImpactCredit.cs:396–405,433–449`. Still owes all current evidence. |
| An Impact intent or a successful replay is credit | `RcImpactSelection.cs:314–323` marks the preliminary state false. `NightlyRun.cs:673–720` admits the retained attempt and supplies a matching proof to the verdict. A Windows final, zero test/report/run exits, delivery, same clean live pin, journal, policy, complete schedule, discovery, terminal evidence and strict Linux packs are required. See `RcImpactCredit.cs:138–204,322–350,490–535,673–704,743–805,911–960`. The file header about permanent ineligibility is obsolete. |
| Reusing 0f06bca6 or 9c8653bc via restart | A restart additionally binds the seed to the candidate ID computed from the **current line** and old SHA. The retained attempts belong to 12-30, not 12-31. `-AcceptCrossCandidateSeed` cannot bridge lines. Even on one line, unverified passes rerun and Whole permits zero skips. `QualificationRestart.cs:85–93,118–135,163–193,246–273`, `RcImpactCredit.cs:268–291,408–430,451–481,716–725,765–802`. Never rename evidence. |
| Incremental or its Full fallback | Neither earns release credit. Approval, two shadow IDs, sweep younger than seven days and an ancestor inventory are separate conditions. `RcIncrementalCut.cs:98–162`, `NightlyRun.cs:707–708`. |

## Decisions

- **D-1.** Use B only as the last common source and use a master pin unchanged once the invariant gate passes. This follows the [Impact procedure](../../release-gates.md#impact-qualification-and-human-publication-card-2607), rehearses the actual plan and preserves the repair workflow. Full is a valid alternative, with no time saving here. Choose one mode per candidate. Mixed Full authority and Impact evidence refuse (`ReleaseGatePublication.cs:92–110`).
- **D-2.** If a published base is required by a separate decision, the Merge owner can integrate P on the **new cut side** with M as first parent, leaving master untouched. Use a real reviewed two-parent integration, inspect conflicts and require the resulting tree to equal M to call it the same content. It is a different SHA. Re-pin, check ancestry, regenerate both selections and re-prove it. Identical content still runs whole. There is no reason to change history for speed.
- **D-3.** Freeze M for the estimate. If choosing a later tip repeat selection, pricing, pin gates and replay for that tip. Do not remove a build input from the range to shrink the result. A change in the live rc head invalidates credit. Only the operator may stop a live qualification.

## Selector experiment on Linux

The following reproduces the two-ended reads from the assigned worktree. The temporary export supplies the exact test census, project files and index at M. Its Git file locates the assigned object database for read-only two-ended diffs. No build, status proof or run is taken from the export. Use a normally pinned checkout for real qualification. Each CLI driver gets its own lease. Keep slot diagnostics out of the JSON.

```sh
set -eu
B=886848cee520617220d77cbe670f5cad3fd7d460
P=47f2f8a085228f6420a13ceeb48d598f82b5ae8f
M=f3aa6f987deb7f9f17f0684fc14adc303d7e7258
git merge-base "$P" "$M"
D=$(mktemp -d)
mkdir "$D/tree"
git archive "$M" | tar -x -C "$D/tree"
cp .git "$D/tree/.git"
rc_read() {
  label=$1
  shift
  scripts/antiphon build-slot --label "$label" -- scripts/antiphon "$@" > "$D/$label.out" || return $?
  sed '/^BUILD SLOT/d' "$D/$label.out" > "$D/$label"
}
for base in "$B" "$P"
do
  rc_read "$base.json" impacted-classes --repo "$D/tree" --range "$base..$M" --release-uncapped --json
  for os in windows linux
  do
    rc_read "$base-$os.md" merge-subset-plan --repo "$D/tree" --range "$base..$M" --platform "$os"
  done
done
rc_read props.json impacted-classes --repo "$D/tree" --path Directory.Build.props --release-uncapped --json
rc_read inv.json impacted-classes --repo "$D/tree" --repository-invariants --json
rc_read subset.json impacted-classes --repo "$D/tree" --range "$B..$M" --merge-subset --json
scripts/antiphon build-slot --label RB -- scripts/antiphon qualification-replay-impact --expected-source-sha "$M" --baseline-sha "$B" --selection "$D/$B.json"
# Negative comparison last. Expect exit 1 and impact-ancestry.
if scripts/antiphon build-slot --label RP -- scripts/antiphon qualification-replay-impact --expected-source-sha "$M" --baseline-sha "$P" --selection "$D/$P.json"
then
  echo "unexpected acceptance" >&2
  exit 1
else
  test "$?" = 1
fi
```

| Two-dot range | Classes | Project/class entries | Owed only | Projects | Portable / Windows filters | Explicit whole suites | Incomplete reasons | Replay |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| B..M | 2,199 | 2,229 | 1,185 | 94 | 97 / 7 | 56 | 141 (1 allowlisted, 37 build inputs, 103 unmapped) | ACCEPTED, 0 |
| P..M | 2,197 | 2,227 | 1,185 | 94 | 97 / 7 | 56 | 140 (1, 37, 102) | REFUSED impact-ancestry, 1 |

Both selectors exit 0 with `complete=false` and `summary.rcChunks.mapped=false`. They report 680 and 676 paths with `--no-renames` (`ImpactedClasses.cs:399`), compared with 578 and 574 files in ordinary Git shortstat. Both match 37 kinds and 26 owed records. The props-only control names one class, ServerDockerInputsTests, and both `allowlisted:Directory.Build.props` and `build-input:Directory.Build.props`. **The CARD-2900 pins alone suffice.** Another 36 build inputs independently force Whole. The solution addition itself is recognized as `sln-projects-added`. See `ImpactedClasses.cs:611–622`, `RcImpactSelection.cs:149–175,231–254` and `NightlyDispatch.cs:274–310`. The global Whole flag overrides the apparent narrowing to 56 suites.

## Performance budget

**Qualification.** Full and the accepted fresh Impact run all groups of the 99 suites in `tests/test-execution-policy.json` under `profiles.rc.requiredSuites` (96 native .NET, E2E, client and scripts), with Windows exclusions, repository invariants and no carry. The two other policy suites are herdr and codex. Include the new server-task-reply suite. The historical nine-suite prose is stale. This is the exact roster query at M.

```sh
node -e 'let p=require("./tests/test-execution-policy.json"); console.log(p.profiles.rc.requiredSuites.join(" "))'
node -e 'let c=require("./scripts/lib/nightly-class-costs.json").classes,r=require("./tests/Shared/expected-duration-roster.json").classes; for(let [n,x] of Object.entries(c)) if(x.seconds!==r[n]?.seconds||x.basis!==r[n]?.basis)throw Error(n); for(let [b,a] of Object.entries(Object.groupBy(Object.values(c),x=>x.basis)))console.log(b,a.length,a.reduce((s,v)=>s+v.seconds,0)/60)'
```

| Class pricing at M | Rows | Minutes |
| --- | ---: | ---: |
| measured | 634 | 1,025.58 |
| trx | 370 | 138.38 |
| pace | 5 | 249.93 |
| observed-bound | 24 | 814.77 |
| conservative-bound | 36 | 632.83 |
| Total once | 1,069 | **2,861.50** |

The same 171,690 seconds occur in both files with zero mismatches. The duration roster is a projection (`ExpectedDurationRosterFile.cs:1–4`). These are packing weights over 14,161 historical nodes. E2E alone prices at 1,162.5 minutes. A simple last-segment class-name join to the two selections would price 758 rows each at 2,521.57 and 2,563.17 minutes respectively. Both omit classes that run and conflate names. Neither is elapsed time. Current discovery determines eligible UIDs, splits and class counts. Prices are per node with fallback weights and a 900 s grouping target (`NightlyTestsPlan.cs:27–41,194–221,273–294,514–540`). Only the actual `groups-planned-*.json` and `dispatch-schedule.json` give exact new chunk IDs.

By namespace the same totals are Antiphon.Tests 1,028 rows / 1,695.82 min, E2E 35 / 1,162.50, Migrations 4 / 2.85 and TestSupport 2 / 0.33. Several split assemblies share the same namespace. For example, the file charges 530 min for the landing E2E class whose measured complete wall is 53 min 49 s. To reproduce these totals and the two deliberately partial joins, run this from the Linux reproduction shell above.

```sh
node - "$D" "$B" "$P" <<'JS'
const [root, ...bases] = process.argv.slice(2)
const rows = Object.entries(require(root+'/tree/scripts/lib/nightly-class-costs.json').classes)
function price(label, a) {
  console.log(label, a.length, a.reduce((s,[,v])=>s+v.nodes,0), (a.reduce((s,[,v])=>s+v.seconds,0)/60).toFixed(2))
}
for (const [key,a] of Object.entries(Object.groupBy(rows,([k])=>k.split('.')[1]))) price(key,a)
for (const base of bases) {
  const names = new Set(require(root+'/'+base+'.json').classes.map(x=>x.class))
  price(base,rows.filter(([k])=>names.has(k.split('.').at(-1))))
}
JS
```

Use the [CARD-2840 desktop sample](../../investigations/2026-12-28-release-run-in-half-the-time.md#1-where-the-ten-hours-go) for wall time. Run 8d38f36d had 410 groups / 600 min reported while in flight. Antiphon.Tests 170 / 304, E2E 81 / 130, ServerStack 15 / 69, SessionRunner 23 / 22, rest 121 / 75. Earlier run 419ed669 took 13.74 h. Reserve 10–14 h provisionally. This is neither a bound nor p95. An older run reached 1,378 min. Desktop load, build and the actual 0f06bca6 elapsed time are unavailable here. Do not sum per-case times. The only cost-file delta adds 1,800 seconds of provisional weight for six new E2E cases.

**Before qualification.** Both ranges gave identical cut plans per OS. Grade these separately from the 99 suites.

| Lane | Antiphon.Tests rows / min | Other rows / min | Total row-min | Longest row |
| --- | ---: | ---: | ---: | ---: |
| Windows | 5 / 7 | 59 / 181 | 188 | 30 |
| Linux | 7 / 18 | 53 / 172 | 190 | 30 |

The initial two invariant rows have 12 estimated minutes. The full sweep has 22 portable rows, zero additional Windows-only rows and 52 estimated minutes (`QualificationInvariantPreflight.cs`, one main at 10 and 21 at 2). Run the sweep on Windows. The serial Windows allowance from these and cut rows alone is 252 minutes. The Linux companion plans below add 16 row-minutes per project separately from the Linux cut. Reserving those minutes on top of qualification gives roughly **14–18 hours of desktop time** before extra probes, images, build, queue, gaps or repairs. Some rows have no class cost. These defaults are provisional estimates. No test or product timeout changes. Verify the defaults against actual receipt durations before treating them as deadlines.

Share a warm native-output build per project in each checkpoint group. The actual rc uses one solution build and one discovery per native suite, with one Windows chunk at a time. Keep fixture setup per session, isolated schemas/templates and the deliberate real child launches of ownership and teardown probes. Record queue, build, client install, discovery, container readiness, migration/clone, host start, DB/HTTP, process spawn/wait, body and teardown separately by SHA, host, load, run, group and case. Missing phases and per-test process costs are unknown. Use the current pin's first run for calibration. Preserve logs, `summary.json`, `timing-<run>`, manifests, diagnostics, JSONL and TRX. Use the per-test and row samples for p95 and about 2× p95 on any future timeout proposal. The owner owes a performance Debug with these selections and timings for work over 30 minutes under [R1–R5](../../test-performance-standards.md), including this long run. A long run grants no stop authority.

## Execution slices for the release owner

These commands are for later, under separate authority. Follow [cut receipts](../../orchestration-loop.md#rc-cut-receipts), [pin requirements](../../release-gates.md#before-the-cuts-card-2872) and the [supervisor procedure](../../../.claude/skills/antiphon-rc-qualification/SKILL.md). Stop on failed, refused or missing proof. A checkpoint `run` ending 75 needs `checkpoints wait --run <id>` until terminal. Exit 4 is a slot timeout. All commands below are sequential. The checkpoint executor, invariant preflight, image builds and supervised launch already lease their own work. Do not wrap those a second time. No low-load wait.

### 1. Pin and prepare both lanes

Confirm the once-per-UTC-day feature window, previous line fixed and active on both hosts, applicable startup proofs, clean checkout and free shared native lock. A tag alone cannot confirm activation. Use the private owned Windows qualification clone, with its existing nightly ownership marker and expected origin, separate state and logs. `release-candidate` can use its own release producer clone. Neither a linked worktree nor an arbitrary clone with a new marker qualifies (`NightlyRun.cs:1125–1137`). Retain old candidates unchanged.

The orchestrator reads `GET /api/runner-defaults`, `GET /api/session-runners` and the scoped pipeline before dispatch. The planning snapshot showed eligible Windows and Linux, default revision 2, Linux pool `degraded=false`, 48/100 open quarantine directories. Open directories differ from this lease's newly quarantined count. Stop on degradation or a nonzero reset quarantine count. Use the first Linux task of the run for the cold witness, with its prepared cut and companion brief.

```sh
scripts/antiphon delegate create --role Merge --worktree --platform Linux --cold-workspace --start-ref "$M" --title "rc/2026-12-31 Linux cut" --goal-file "$brief"
# First command in that task, before CLI bootstrap. Require count 0 and record task ID.
git status --porcelain --ignored | grep -cE '(^!! |/)(bin|obj|node_modules|dist)/$'
```

Use PowerShell 7 in each clean root at M. On Windows, from the released and authorized clone, `git fetch origin master` and `git checkout --detach $M` prepare the chosen pin without moving a branch. Preserve any owned checkout from an earlier attempt that still needs its original state. Use the launcher's generated .exe after bootstrap. The following common setup is shared by the remaining steps.

```powershell
$ErrorActionPreference = 'Stop'
$B = '886848cee520617220d77cbe670f5cad3fd7d460'
$M = 'f3aa6f987deb7f9f17f0684fc14adc303d7e7258'
$line = 'rc/2026-12-31'
$id = 'rc-2026-12-31-' + $M.Substring(0,12)
$checkout = (Get-Location).Path
if ((git rev-parse HEAD) -ne $M -or (git status --porcelain --untracked-files=no)) { throw 'wrong or dirty pin' }
if ($IsWindows) {
    $root = 'C:\Antiphon\releases'
    $candidate = "$root\candidates\$id"
    git config --local core.longpaths true
    .\scripts\antiphon.cmd qualification-preflight --checkout-root $checkout
    if ($LASTEXITCODE) { throw 'preflight' }
    $cli = "$checkout\scripts\antiphon.exe"
    $osName = 'windows'
} else {
    $cli = "$checkout/scripts/antiphon"
    $osName = 'linux'
}
function Invoke-RcTool {
    & $cli @args
    if ($LASTEXITCODE) { throw "rc command exit $LASTEXITCODE" }
}
function Read-RcOutput {
    $lines = Invoke-RcTool build-slot --label rc-read '--' $cli @args
    $lines | Where-Object { $_ -like 'BUILD SLOT*' } | Out-Host
    $lines | Where-Object { $_ -notlike 'BUILD SLOT*' }
}
```

**Windows before either cut group.** The first command checks generated files. The second covers the skip guard described above. The full invariant sweep includes all projects. Use the intended Linux-amd64 Buildx context with provenance, or run the same image command on the appointed Linux builder and transfer the original receipt. Do this work once at M. Stage the proof directly at the future candidate ID. `ReleaseCandidate.cs:231–261` needs an existing ref, so the first pin gates must precede the creation of that ref. Bind their reports to the journal only if its SHA matches exactly. Never advance the ref over red rows.

```powershell
Invoke-RcTool qualification-invariant-preflight --merge --expected-source-sha $M
Invoke-RcTool qualification-invariant-preflight --expected-source-sha $M
$context = docker context show
Invoke-RcTool release-image-proof --sha $M --context $context --output $candidate
```

### 2. Strict cut proofs on Linux and Windows

Generate both lane plans from the actual SHA. Save diagnostics separately. Put the long rows first inside each of the two groups. The emitted build names are identifiers for the importer. All builds use native bin and obj. Compare selected cases against compiled TUnit discovery including argument expansions before accepting a row. Use `--serial` for the requested one-at-a-time execution without changing the rows. Keep the invariant inventory with `sourceSha` and rows of `id,project,filter,uids`. The cut companion rows here do not replace step 4.

```powershell
Invoke-RcTool build-slot --label rc-tool '--' $cli checkpoints --version
New-Item -ItemType Directory -Force -Path .antiphon/checkpoints | Out-Null
$stem = ".antiphon/checkpoints/rc-$osName-$id"
Read-RcOutput impacted-classes --merge-subset --range "$B..$M" --json |
    Set-Content "$stem.json" -Encoding utf8NoBOM
$cut = Read-RcOutput merge-subset-plan --range "$B..$M" --platform $osName
$rows = @($cut | Where-Object { $_ -like '| CP-*' })
$expected = if ($IsWindows) { 64 } else { 60 }
if ($rows.Count -ne $expected) { throw 'reconcile changed cut roster' }
$main = @($rows | Where-Object { $_.Contains('| tests/Antiphon.Tests ->') })
$other = @($rows | Where-Object { !$_.Contains('| tests/Antiphon.Tests ->') })
$ordered = foreach ($g in @(@{rows=$main},@{rows=$other})) {
    $g.rows | Sort-Object { [int]($_ -split ' \| ')[8] } -Descending
}
@($cut[0..3]) + $ordered | Set-Content "$stem.md" -Encoding utf8NoBOM
Invoke-RcTool build-slot --label rc-import '--' $cli checkpoints import --plan "$stem.md" --out "$stem.yaml"
foreach ($group in @(@{rows=$main},@{rows=$other})) {
    $ids = ($group.rows | Sort-Object { [int]($_ -split ' \| ')[8] } -Descending | ForEach-Object { ($_ -split ' ')[1] }) -join ','
    if (!$ids) { throw 'empty group' }
    Invoke-RcTool checkpoints run "$stem.yaml" --expected-source-sha $M --strict-source --analyzers --serial --rows $ids
}
```

For each group use `Invoke-RcTool build-slot --label rc-validate '--' $cli checkpoints validate --evidence $report --expected-source-sha $M --verify-pack`. For each invariant add `--rows $rowId --required-invariant-cases $inventory`, adding `--require-windows-host` for Windows obligations. Record exact UIDs, counts and missing proof. Use a valid independent project report if a sibling project failed. Follow [bounded recovery](../../orchestration-loop.md#rc-cut-receipts) for outstanding IDs.

**Existing tests affected.** This plan changes no tests. The pin has 37 CARD-1782 kinds, 59 raw filters and 4 Windows filters on B..M. Retain [the table](../../../tests/impacted-classes.json) and computed rows, including migrations and downgrade callers, persistence model, contracts including `ContractSnapshotTests`, the fixed `TestTimingOperationLabelTests`, and `DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`. No remote script function kind matched. Never substitute the seven Windows filters from the uncapped selection for the strict cut.

### 3. Windows checks worth running before the long run

The list targets real deadlines, changed Windows behavior, changed roster and host boundaries. Count a matching successful Windows cut row once for this screening. It still runs in qualification. A new test could not have run at B. A marked or moved existing test may have run there. No case-level Windows execution history was supplied. Check the native counts and treat skips as missing screening coverage. Use full class filters for argument rows and partials. Run the following in the Windows cut root, one build per project if needed, after matching the project to compiled discovery. Do not run during a native qualification.

```powershell
function Invoke-RcProbe($project, $filter) {
    Invoke-RcTool build-slot --label rc-probe '--' dotnet run --project "tests/$project" -c Debug --no-build '--' --treenode-filter $filter
}
# Build any project absent from the matching Debug cut outputs first
# Invoke-RcTool build-slot --label rc-probe-build '--' dotnet build "tests/$project" -c Debug
Invoke-RcProbe Antiphon.Desktop.Tests '/*/*/WindowsStartPriorityTests/A_child_inherits_normal_or_below_normal_on_cpu_io_and_page_and_the_parent_returns'
Invoke-RcProbe Antiphon.Desktop.Tests '/*/*/(AutostartInstallTests*)|(DevAspireTests*)/*'
Invoke-RcProbe Antiphon.Tests.Scripts '/*/*/ScheduledTaskRegistryTests/A_disabled_throwaway_task_round_trips_the_installer_shapes'
Invoke-RcProbe Antiphon.Server.DataRetention.Tests '/*/*/TaskReferenceReaderTests/The_worktree_identity_hold_scales_to_20000_tasks'
Invoke-RcProbe Antiphon.Server.SessionQueue.Tests '/*/*/Card2906HotProbeTests/*'
Invoke-RcProbe Antiphon.E2E '/*/*/IsolatedSessionRunnerTeardownTests/*'
Invoke-RcProbe Antiphon.Server.LandPublication.Tests '/*/*/LandIndexCustodyTests/(Restart_joins_the_interrupted_driver_tree*)|(Restart_after_gate_exit_joins_the_blocked_driver_before_admission*)|(Unproven_windows_tree_keeps_the_journal_and_refuses_admission*)'
Invoke-RcProbe Antiphon.Tests.Release '/*/*/LandAuditToolResolverTests/AToolInUseCannotBeReplacedAndRefuses'
Invoke-RcProbe Antiphon.Tests.Release '/*/*/LandGraphOuterTimeoutTests/*'
Invoke-RcProbe Antiphon.Tests.Release '/*/*/LandGraphEvaluationTests/(C2897_SeparateProjectsKeepTheirOwnProbeDiagnostics*)|(WallClockTimeoutStatesTheMeasuredWait*)|(KillDuringPass2LeavesParentListingUnchanged*)|(ScriptKillDuringPass2LeavesParentListingUnchanged*)'
Invoke-RcProbe Antiphon.Server.Settings.Tests '/*/*/AgentRegistrySettingsTests/The_shipped_codex_definition_resolves_to_a_real_executable_on_this_machine'
Invoke-RcProbe Antiphon.SessionRunner.Tests '/*/*/(BuildSlotEndToEndTests*)|(BuildSlotHistoryTests*)|(BusySessionGateTests*)|(C1514HostLoadSpoolTests*)|(C1514HostLoadWireTests*)|(C1514SamplerTickCpuTests*)|(PhoneHomePendingPlacementCleanupTests*)/*'
Invoke-RcProbe Antiphon.Server.PhoneHome.Tests '/*/*/PhoneHomeBackpressureTests/(C2909_negotiated_compressed_bundle_returns_credit_for_each_prompt*)|(C2909_window_splits_ready_rows_before_a_barrier*)|(C2909_ready_burst_wire_cost_order_and_rollout*)'
Invoke-RcProbe Antiphon.Server.TaskReply.Tests '/*/*/(WorkerModeTests*)|(BlockedReplyReportRetentionTests*)|(ContinuationSettlementTests*)/*'
Invoke-RcProbe Antiphon.Server.Git.Tests '/*/*/WorktreeLockDiagnosticsWindowsTests/*'
Invoke-RcProbe Antiphon.Server.Git.Tests '/*/*/WorktreeNoFollowDeleteTests/(C2137_Windows_not_ready_is_unavailable_and_preserves_nested_cleanup*)|(C847_WindowsHeldEntryIsDeletedOnlyByARevalidatingWalk*)|(C1717_B3_WindowsOpenWriterRefusesTheDelete*)'
Invoke-RcProbe Antiphon.Server.WorktreeCleanup.Tests '/*/*/GitWorkspaceRepositoryProbeTests/C2137_Refresh_through_a_Windows_case_alias_clears_the_original_key'
Invoke-RcProbe Antiphon.Tests.Scripts '/*/*/NightlyNativeOwnershipTests/*'
Invoke-RcProbe Antiphon.Tests '/*/*/AgentTaskDispatchFailureTests/a_git_timeout_fails_one_task_not_the_tick'
Invoke-RcProbe Antiphon.Tests '/*/*/ReviewLayerReviewerCountTests/C2338_Queued_reviewer_replicas_reach_their_recipients*'
Invoke-RcProbe Antiphon.Tests '/*/*/(AgentTaskPoolTests*)|(AgentTaskLandContractEndpointTests*)|(PipelineSpeedIntegrationTests*)/*'
Invoke-RcProbe Antiphon.Tests '/*/*/(HangfireJsonCompatibilityTests*)|(TestClassificationPolicyTests*)/*'
Invoke-RcProbe Antiphon.Tests.Release '/*/*/ReleaseImpactEnvelopeTests/(ReceiptBindingsRefuse*)|(OriginBindingsRefuse*)|(GlobalContractChangesRefuse*)|(GraphAndTrustBindingsRefuse*)|(TrustedProjectBindingsRefuse*)'
```

- **Timing first.** CARD-2896 measures a real 20,000-task query against 2 s (`TaskReferenceReaderTests.cs:296–327`). CARD-2906 has six 180 s cases, one 300 s 50,000-task index build and DB lock/statement limits of 5/60 s. Keep the cold/second-start distinction. Runner spool/wire guards are 22 s, pending placement 15 s, slot history has a 2 s grant check, and the sampler consults native thread time. C2909 exercises the real backpressure window. Dispatch and queued delivery have 120 s guards. P2 admission keeps its Windows 30/90 s guards while changing other platforms. HangGuard now allows two minutes per wait in pool, land endpoint and admission tests.
- **Roster.** `scripts/fixtures/nightly/c1584-e2e-source-roster.txt` adds six cases to three (two concurrent hosts, PID reuse, stale/live owner, occupied port and two real crash points). The updated fixture uses 2 s exit checks and 90 s child waits. Assert 9 in the class, 256 total E2E source cases, 249 required. The paired cost files changed 900 to 2,700 s for that class only. The task-reply split moves slow settlement and creates a worker host. The expected platform skip file itself did not change. Verify the new cases with `/*/*/C1514LandingSplitBudgetTests/C1584_E2EExpandedBudget`.
- **Native.** CARD-2895 adds a Windows-only priority inheritance test with two real children, CPU, I/O and page priorities plus restoration of the parent. Check the disabled scheduled task round-trip at priority 5 and launch settings too. Probe the new Windows job/lock cases including three refusal variants. Graph tests exercise real pass-two child termination, a 300 s probe and copy recovery. The resolver and npm shim now use NativeWindowsGate. Server git and worktree tests moved hosts. Native ownership also depends on the relocated helper's runtime files. A positive launcher-file test on Linux cannot establish job behavior.
- **Check the existing cut TRX first.** Look for `Antiphon.Server.RunnerSettlement.Tests` filter `/*/*/PhoneHomeRollingRunnerTests/C2904_*` (three 120 s methods including a 60 s idle wait), `Antiphon.Tests.Checkpoints.Contracts` filter `/*/*/(CheckpointHeadSourceInProcessTests*)|(CheckpointLargeStampTests*)|(CheckpointStatePublicationTests*)/*` (in-process LF probes, reparse/OneDrive and a held backup), `Antiphon.Tests.Release` filter `/*/*/C2607ImpactReleaseTests/C2902_Three_runs_replay_and_credit_a_conservative_restart`, and `Antiphon.Tests.Invariants` filter `/*/*/C1514LandingSplitBudgetTests/*`. Use those filters only for gaps. For the previous ConPTY failure check `Antiphon.Tests.Tui` with `/*/*/GrokSignInRuntimeTests/*` if original proof is absent. Avoid a Linux-only timing test such as LinuxBuildSlotPhaseTests on this lane.

### 4. Journal, then supply the two Linux packs

Only a separately authorized Merge owner may create the new ref after the strict cut is green. From the approved cut checkout, require the ref absent, then use the exact pin. Stop if another writer already chose a pin.

```sh
git ls-remote origin refs/heads/rc/2026-12-31
# Only if the successful read was empty and all cut gates have cleared
git push origin "$M:refs/heads/rc/2026-12-31"
git ls-remote origin refs/heads/rc/2026-12-31
```

On the desktop, journal that published head, check the exact ID and SHA against M and retain the same-pin preflight and image reports. Use a new release-owned producer clone if needed. The launcher still uses the earlier clean, nightly-owned clone at M.

```powershell
Invoke-RcTool release-candidate --ref $line --release-root $root
$journal = Get-Content "$candidate\candidate.json" -Raw | ConvertFrom-Json
if ($journal.sha -cne $M -or $journal.candidateId -cne $id) { throw 'different candidate' }
```

The Linux companion at the identical pin needs **4 + 87 = 91** cases. The 84 argument-expanded Reset and Rehome cases are 48 + 36. Recompute from source on pin change. One build per project, four rows apiece and independent strict evidence (`RcImpactCredit.cs:808–852,911–960`). This Linux-only helper creates temporary plans, the probe receipt and the expected roster for comparison. Use an owned scratch directory outside the checkout for transfer. The run directories remain original evidence.

```sh
set -eu
M=f3aa6f987deb7f9f17f0684fc14adc303d7e7258
test "$(git rev-parse HEAD)" = "$M"
test -z "$(git status --porcelain --untracked-files=no)"
export M
export L=$(mktemp -d)
mkdir -p .antiphon/checkpoints/rc-companion
probe=/usr/local/lib/antiphon-workspace-holder-probe
test -x "$probe"
printf '{"sha":"%s","path":"%s","sha256":"%s"}\n' "$M" "$probe" "$(sha256sum "$probe" | cut -d' ' -f1)" > "$L/holder.json"
node <<'JS'
const fs = require('fs')
const main = ['CheckpointOutputReleasesAndReusesSlot','ReferenceFolderIsATrackedLinuxDefault','TrackedReferenceFolderReachesSdk']
  .map(m=>'C2368CheckpointSlotLayoutTests/C2368_'+m).concat('HealthEndpointTests/C495_VersionAdvertisesLandV2')
const singles = ['C0824WorkspaceSlotCustodyTests/C0824_UnpushedTipQuarantines',
  'C0824WorkspaceSlotCustodyTests/C0824_UnpushedReflogOnlyCommitQuarantines',
  'C0824WorkspaceSlotProcessScanTests/C0824_CwdHolderDefersThenQuarantines']
const expanded = []
for (const [family, count] of [['Reset',48],['Rehome',36]]) {
  const cls='C0824WorkspaceSlot'+family+'Tests'
  const text=fs.readFileSync('tests/Antiphon.SessionRunner.Tests/'+cls+'.cs','utf8')
  const before=expanded.length
  for(const block of text.split('[Test]').slice(1)) {
    const method=block.match(/public\s+(?:async\s+)?\w+\s+(\w+)\s*\(/)[1]
    const args=[...block.split('public ')[0].matchAll(/\[Arguments(\(.*?\))\]/g)].map(m=>m[1].replace(/[\s"]/g,''))
    for(const a of args.length?args:['']) expanded.push(cls+'.'+method+a)
  }
  if(expanded.length-before!==count) throw Error(cls)
}
const both='(C0824WorkspaceSlotResetTests*)|(C0824WorkspaceSlotRehomeTests*)/*'
for (const [project, methods, extra] of [['Antiphon.Tests',main,[]],['Antiphon.SessionRunner.Tests',singles,expanded]]) {
  const root=process.env.L+'/'+project
  fs.mkdirSync(root)
  const cases=methods.map(x=>x.replace('/','.')).concat(extra)
  fs.writeFileSync(process.env.L+'/'+project+'.expected.json',JSON.stringify({sha:process.env.M,cases}))
  const rows=['### Checkpoints','','| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |',
    '|---|---|---|---|---|---|---|---|---|']
  for(const [i,m] of (extra.length?[both,...methods]:methods).entries()) {
    const filter='/*/*/'+m.replaceAll('|','\\|')
    const minutes=m===both?10:m.includes('OutputReleases')?10:2
    rows.push('| CP-'+(i+1)+' | S1 | tests/'+project+' -> bin-companion/ | companion | '+String.fromCharCode(96)+filter+String.fromCharCode(96)+' | slot | all pass | '+(m===both?extra.length:1)+' | '+minutes+' |')
  }
  fs.writeFileSync('.antiphon/checkpoints/rc-companion/'+project+'.md',rows.join('\n')+'\n')
}
JS
for project in Antiphon.Tests Antiphon.SessionRunner.Tests
do
  stem=".antiphon/checkpoints/rc-companion/$project"
  scripts/antiphon build-slot --label companion-import -- scripts/antiphon checkpoints import --plan "$stem.md" --out "$stem.yaml"
  scripts/antiphon checkpoints run "$stem.yaml" --expected-source-sha "$M" --strict-source --analyzers --serial
  # On 75 wait for that run to finish before continuing with the next project.
done
```

Per project supply `project`, the original absolute checkpoint `runDir` and normalized compiled `discovery` JSON from this build with `sha` and expanded `cases`. Use the exact simple class and method, nonempty argument suffix with no spaces or quotes, and lower-case booleans. Compare to the pinned expected file. Keep actual published paths inside the report. No skipped, rerun, missing or failed cases.

```sh
scripts/antiphon build-slot --label companion-validate -- scripts/antiphon checkpoints validate --evidence "$runDir/report.json" --expected-source-sha "$M" --verify-pack
diff -u <(jq -S '.cases |= sort' "$L/$project.expected.json") <(jq -S '.cases |= sort' "$discovery")
cp "$discovery" "$L/$project/discovery.json"
cp -a "$runDir" "$L/$project/pack"
test -z "$(git status --porcelain --untracked-files=no)"
```

Use Bash for the comparison. Transfer only `holder.json` and the two project directories unchanged to `$candidate\linux\` through the existing evidence handoff. Each project has `discovery.json` and one child directory containing `report.json`, original receipts and `rows/<id>/run.trx`. Checkpoint validation requires the prebuilt tool from step 2. A late pack can be checked by the human on the explicit Impact run.

### 5. Rehearse last, then hand the launch to the owner

On the pinned desktop checkout ensure the private task, log and state paths are outside the checkout. The pinned machine needs Docker, the normal Windows tooling and report delivery. Keep the solution build in clean mode. Do not inject `-Suites`, a manual trigger, a seed or `-NoReport`. Use one fresh ID throughout.

```powershell
$run = [guid]::NewGuid().ToString('N')
$task = "$root\task-$run"
$state = "$root\state-$run"
$logs = "$candidate\logs"
$record = "$task\launch-record.json"
$selection = "$task\uncapped.json"
New-Item -ItemType Directory -Path $task,$state | Out-Null
Read-RcOutput impacted-classes --range "$B..$M" --release-uncapped --json |
    Set-Content $selection -Encoding utf8NoBOM
$nightly = @('-NoSync','-CheckoutRoot',$checkout,'-Ref',$line,'-ExpectedSha',$M,
    '-CandidateId',$id,'-Profile','rc','-Trigger','rc','-RunId',$run,
    '-ReleaseRoot',$root,'-StateRoot',$state,'-LogRoot',$logs,
    '-SelectionMode','Impact','-BaselineSha',$B,'-ImpactSelectionPath',$selection)
@{checkoutRoot=$checkout;expectedSha=$M;nightlyArguments=$nightly} |
    ConvertTo-Json -Depth 4 | Set-Content $record -Encoding utf8NoBOM
Invoke-RcTool qualification-preflight --checkout-root $checkout
$answer = Read-RcOutput qualification-replay-impact --selection $selection --baseline-sha $B --expected-source-sha $M
if ($answer -cne 'ACCEPTED') { throw 'replay refused' }
```

Stop before launching unless rehearsal exits 0 and prints ACCEPTED. This is the final **selection** rehearsal. The launcher repeats it before taking its slot (`QualificationLaunch.cs:168–192`). Actual credit requires the completed attempt. If refused, correct the pin or inputs rather than editing a stored green.

For the authorized Windows launch only, use the candidate's own starter through Win32_Process Create. The command below assumes the normal space-free release paths. Observe the recorded identity and success of the starter before treating this as launched. Keep the operator's watchers under the [rc skill](../../../.claude/skills/antiphon-rc-qualification/SKILL.md).

```powershell
$cmd = "cmd.exe /d /c $checkout\scripts\antiphon.cmd qualification-start-supervisor --task-root $task --launch-record $record --log-root $logs --state-root $state --run-id $run"
$started = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine=$cmd;CurrentDirectory=$checkout}
if ($started.ReturnValue) { throw 'starter creation failed' }
# After the identity is recorded
& $cli qualification-observe --task-root $task --state-root $state
& $cli qualification-eta --timing-root "$logs\timing-$run"
```

Require the matching terminal run, credit kind rc-release and candidate green. Preserve the complete attempt, bound files, logs, timing, identity, diagnostic, client JSON, Linux packs and TRX. No automatic publish. The human checks `scripts\antiphon.cmd publish-release --candidate-id $id --impact-run $run --release-root $root --checkout-root $checkout --what-if` after the run. A missing pack can be staged for that preview. Confirm executed groups and zero carried. Publication and promotion are separate human actions.

On a later same-line repair, prepare the new pin with the same gates. Use `scripts\antiphon.cmd qualification-plan-restart --stopped-run-directory $oldLog --old-sha $old --new-sha $new --repo $checkout --release-root $root --output-directory $empty` with `--carry $previous\restart-carry.json` if inherited. Rehearse `scripts\antiphon.cmd qualification-replay-impact --plan $empty\restart-selection.json --ref $line --release-root $root --expected-source-sha $new` and take the printed LAUNCH arguments intact. Preserve the chain. Supply actual run directories and full identifiers.

## Known issues

The private desktop summaries, intervening attempts and present load were unavailable. Read the requested 0f06bca6 calibration file on Windows with the following command. Use the wall and the suite timeline to update the reservation (`NightlyTests.cs:799–819`). Keep the original evidence private.

```powershell
$oldLogs = 'C:\Antiphon\releases\candidates\rc-2026-12-30-886848cee520\logs'
$sample = @(Get-ChildItem $oldLogs -Recurse -File -Filter summary.json |
    ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } |
    Where-Object { $_.runId -like '0f06bca6*' -and $_.sha -eq $B })
if ($sample.Count -ne 1) { throw 'locate the original 0f06bca6 summary by full run ID' }
$sample | Select-Object startedAt,completedAt,durationSeconds,suiteTimeline
```

Linux cannot certify Windows execution or predict the new discovery schedule exactly. The plan assumes sole ownership of scratch and output paths. Concurrent outside replacement can invalidate those files and is unsupported under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29). The remote rc writer is independent and the credit gate checks the live ref.
