# Portable checkpoints for rc/2026-12-23, attempt 18

Run on native server2 Linux at `4cc0a91cf320b7b677d77c533fafc8270ecf9273`. The plan commit is for handoff only. Keep HEAD pinned and use fresh proof throughout. Outside changes to this worktree or its evidence are unsupported and can invalidate the result.

## What changed since attempt 17

Attempt 17 revision 2 is plan `545a0b01faa89ea27d09e3289fda0e69a88b5739` (61 rows: main 21, other 40) at pin `ac430b2136b95d525827fead9a718a3127a83e21`. This attempt's pin is nine commits later. Those commits change `QualificationRestart.cs`, `NightlyDispatch.cs`, `RcImpactCredit.cs`, `RcImpactSelectedClass.cs`, `RcImpactSelection.cs`, `StoppedSeedFiles.cs`, two restart-planner fixtures, and the test classes `PostLandEarlyWarningTests`, `QualificationRestartTests`, `C2607ImpactReleaseTests` and `RcImpactSelectedClassTests`.

The merge subset was regenerated for base `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`..this pin. It was not copied from attempt 17. The result is the same 40 portable rows, filters, order and digest, the same four Windows rows, and the same 69-entry expected-platform-skips digest. `migrations` is true.

Whole-class rows were added only for test classes those commits touch that this selection does not hold:

- `PostLandEarlyWarningTests` (`tests/Antiphon.Tests`, 25 cases) is new. The 25 are the class's `[Test]` methods. Fixture strings in that file are not cases.
- `QualificationRestartTests` (`tests/Antiphon.Tests.Scripts`, 51 cases) is new. The 51 counts each `[Arguments]` row. The class has no `[Skip]`.
- `C2607ImpactReleaseTests` and `RcImpactSelectedClassTests` are touched again and already have whole-class rows from attempt 17. Those rows stay.
- `NightlyCoreGoldenTests` is already the whole class inside `CP-merge-subset-tests`. The commits since `ac430b21` do not touch it, so it gets no extra row. Same precedent as `TestTimingOperationLabelTests`.
- `NightlyTestsParityTests` is not in the selection and is not added.

Sixty-three rows: the 40 portable selector rows (including the four `CP-cut-companion-*` rows), `CP-cut-CheckpointContractDependencyTests`, the attempt 17 whole-class rows, and the two rows above. Main 22, other 41, 24 projects.

## When to stop

- On an ordinary test failure, including a failing RepositoryInvariant test or a missing required UID, record it and let the current group finish, then run the other group too, so one attempt shows every failure. The cut is still RED if anything failed. Say so in the first line and certify nothing beyond what the tool certifies.
- Stop immediately only on a build failure, a refusal, a source mismatch, a missing host, an unleased operation, an invalid required proof or a hard-linked esbuild refusal. If an owned checkpoint is active, use `scripts/antiphon checkpoints stop "$run"` and await its terminal result.
- After both groups have ended, make exactly one recovery run for each failed group. It covers every outstanding row of that group: one red row voids the receipts of its whole report ([rc cut receipts](../orchestration-loop.md#rc-cut-receipts), steps 2 and 3). Do not split that into several small recoveries. A second red is red. Never raise a timeout. List each failing test with its message and the load at the time. Exclude only a row that already has independent valid evidence at this pin. Do not rerun a group whose report validated.
- No source repair, cache or staging workaround, rc ref update, qualification launch, tag, publication or promotion. Push only the plan branch and, on failure, the evidence branch.

## Reproduce the selection

The [cut groups](../orchestration-loop.md#rc-cut-receipts) use all 40 portable rows from the 44-row merge subset. Windows owns the other four. The four `CP-cut-companion-*` rows (CARD-2691) cover one `Antiphon.Tests` case each that Impact admission requires. They run on the main group's warm build and earn no Impact admission credit.

Attempt 17's twenty-one extra rows are kept. `RcFailedFirstPlannerTests`, `ReleaseCutTests`, `SourceRevisionStampContractTests`, `AntiphonCliLauncherTests`, `RcFailureHistoryTests` and `AntiphonAppFixtureHostPathTests` failed Impact run 0c6601c5. `C2531HeldSyncDebtTests` and `BootStallAttentionTests` failed Impact run 157dc39a. `DelegateWatchScriptTests`, `LandNonCodeSkipTests`, `StagedHelperBuildTests` and `BuildOutputNestingTests` are named by the caller. `C0824WorkspaceSlotRehomeTests` and `C0824WorkspaceSlotResetTests` are `[NativeLinuxOnly]`, so Windows skips every case and only this Linux part can prove them. `CheckpointContractDependencyTests` checks the [script host dependency](../investigations/2026-12-23-why-missed-checkpoint-contracts-script-host.md). `SlackResilienceTests`, `TelegramResilienceTests` and `SettingOverridesApiTests` are the attempt 16 additions. `C2607ImpactReleaseTests`, `RcImpactSelectedClassTests` and `ExpectedPlatformSkipRosterTests` are the attempt 17 additions (minimums 6, 6 and 3). `TestTimingOperationLabelTests` and `AppHostRestartTests` get no extra row because the selection already holds them whole. `GitInProcessAssemblyTests` is held whole by `CP-invariants-antiphon.gitinprocess.tests`.

Use Bash at the worktree root. Set `plan_sha` to the caller's full plan SHA before the block: the plan commit on `feat/card-task-a867bab6-plan`. Its tree is the pin's tree plus this file. The branch tip above it is an empty commit whose message names the plan SHA, row counts and digests. Read that commit through Git without checking it out. Use Node for data scripts. Direct builds use native `bin/` and `obj/`. Checkpoint rows use the `bin-cut18-*` outputs in the table.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=4cc0a91cf320b7b677d77c533fafc8270ecf9273
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END {exit bad}'
git fetch origin refs/heads/feat/card-task-a867bab6-plan
git merge-base --is-ancestor "$plan_sha" FETCH_HEAD
test "$(git diff --name-only "$pin" "$plan_sha")" = docs/rc-cut-plan/portable-checkpoints.md
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut18-linux-XXXXXXXX")
export ev pin
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
scripts/antiphon impacted-classes --merge-subset --range "$base..$pin" --json > "$ev/merge-subset.json"
node <<'ENDNODE'
const fs = require('node:fs')
const assert = require('node:assert/strict')
const sha = data => require('node:crypto').createHash('sha256').update(data).digest('hex')
const dir = process.env.ev + '/'
const selection = JSON.parse(fs.readFileSync(dir + 'merge-subset.json'))
assert(selection.ok && selection.migrations)
assert.equal(selection.windowsFilters.length, 4)
const {entries} = JSON.parse(fs.readFileSync('tests/expected-platform-skips.json'))
const roster = entries.map(e => [e.platform, e.test, e.reasonClass?.trim() || 'platform', e.reasonPrefix]
  .join('\n')).sort().join('\n')
assert.equal(entries.length, 69)
assert.equal(sha(roster), '5081e08209b58a44949438b01883b0baa86ff645a6e31c45ec63826a487f07dd')
const rows = fs.readFileSync(dir + 'portable-checkpoints.md', 'utf8').split(/\r?\n/)
  .filter(line => line.startsWith('| CP-')).map(line => {
    const [id,,build,group,quoted,covers,,min,minutes,serial] = line.slice(2).split(' | ')
    const project = build.split(' -> ')[0]
    assert.equal(serial, 'false')
    assert.equal(group, project === 'tests/Antiphon.Tests' ? 'main' : 'other')
    return {id, project, group, treenodeFilter:quoted.slice(1,-1).replaceAll('\\|','|'),
            order:parseInt(covers,10), min:Number(min), minutes:Number(minutes)}
  })
const tsv = list => list.map(r => [r.id, r.project, r.treenodeFilter].join('\t')+'\n').join('')
const selected = rows.filter(r => Number.isInteger(r.order)).sort((a,b) => a.order-b.order)
assert.equal(selected.length, 40)
assert.equal(new Set(rows.map(r => r.id)).size, 63)
assert.equal(new Set(rows.map(r => r.project)).size, 24)
assert.equal(tsv(selected), tsv(selection.filters))
assert.equal(sha(tsv(selected)), 'e5abbd4587835e347b69032f4de8ee667eb28d9b6f232ba16c3abbbc2812eedf')
assert.equal(sha(tsv(rows)), '23b51eb76536c71ed9c89d058608a0f93fe497d947a083fbae18569dfc0b5a1c')
fs.writeFileSync(dir+'rows.tsv', tsv(selected))
fs.writeFileSync(dir+'manifest-rows.tsv', tsv(rows))
for (const [group,count] of [['main',22],['other',41]]) {
  const batch = rows.filter(r => r.group === group)
  assert.equal(batch.length, count)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  fs.writeFileSync(dir+group+'.ids', batch.map(r => r.id).join(',')+'\n')
}
console.log('Verified portable rows, execution order, two groups and expected skips')
ENDNODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut18-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" > "$ev/import.log" 2>&1 < /dev/null
cat "$ev/import.log"
sha256sum "$manifest" | tee "$ev/manifest-sha256.txt"
```

Compare the imported IDs, project mappings, filters, minimums, estimates and nonserial settings with the table. The migration rule sets the main subset estimate to 60 minutes and produces a 180-minute timeout advisory. The main invariant estimate of 12 minutes is carried over from attempt 11, whose row took 286 s on Linux. Measure this cut independently. Covers numbers give original selector order. TSVs contain ID, project and unescaped filter separated by tabs, UTF-8 without BOM with LF after each row.

## Prepare each group

Run the twenty-two main rows first. Start the other 41 once the main run has ended, whether it was green or had ordinary test failures. The second group's preparation (client build, Chromium, discovery builds) may be done before the first group, one build at a time. Keep the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723) in this worktree with warm native `bin/` and `obj/` for direct builds, a single build at a time, separate slot leases for direct drivers and isolated test runners. Checkpoint rows use their table output and take their own slot. Capture wall times, slot grants and build logs. Keep all evidence inside the assigned worktree. Place scratch evidence under `$ev` and original runs in `.antiphon/checkpoints/`.

Before second-group discovery, prepare E2E. If Chromium is missing on the host, install it with the `playwright.ps1 install chromium` of the built E2E output, and report it. If dependencies are absent use `scripts/antiphon build-slot --label cut18-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut18-client-build -- npm --prefix client run build`.

Capture source-verified compiled TUnit discovery for each project with an invariant in the group and for Contracts in the second group. In the first group also capture discovery for `tests/Antiphon.Tests` and keep the complete case lists of `DelegationDispatchRecoveryBoundaryTests`, `C2531HeldSyncDebtTests`, `BootStallAttentionTests`, `TestTimingOperationLabelTests`, `RcFailedFirstPlannerTests`, `ReleaseCutTests`, `SourceRevisionStampContractTests`, `AntiphonCliLauncherTests`, `LandNonCodeSkipTests`, `StagedHelperBuildTests`, `BuildOutputNestingTests`, `C2607ImpactReleaseTests`, `RcImpactSelectedClassTests`, `ExpectedPlatformSkipRosterTests` and `PostLandEarlyWarningTests`, plus the four companion cases. In the second group also keep the case lists of `AppHostRestartTests`, `DelegateWatchScriptTests`, `RcFailureHistoryTests`, `AntiphonAppFixtureHostPathTests`, `C0824WorkspaceSlotRehomeTests`, `C0824WorkspaceSlotResetTests`, `GitInProcessAssemblyTests`, `AgentContextContractTests` and `QualificationRestartTests`, from discovery where the group captures it and otherwise from fresh TRX. A class with constructor arguments shows them in its type name. Set `project` to the corresponding table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut18-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut18-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

The nonempty Contracts host must come from the build before the rows run. Preserve its path, hash and build log. Never stage it manually.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to read complete multiline records. Retain assembly and diagnostic hashes. For each of the 11 namespace rows, match `/*/*.Invariants/*/*` in its project, confirm the namespace ends in `.Invariants` and require the same membership as the `RepositoryInvariant` category. Reject duplicates, mismatches and empty selections. Set `inventory` to the group's JSON file with `sourceSha` and a `rows` array of `id`, `project`, `filter` and expanded `uids`. Separately retain the full discovered case lists named above and the required Contracts cases. `PostLandEarlyWarningTests` must discover 25 cases and `QualificationRestartTests` 51. If either count differs, stop before the groups and correct the plan minimum. Do not run a row whose floor cannot be met.

## Execute and validate

Use `group=main` first. Use `group=other` once the first group has ended and been validated, even if it had ordinary test failures. Only the immediate-stop cases above end the attempt. Let the scheduler lease each build and carry its lease into its first row where applicable. No quiet host is needed (operator, 2026-12-25: these tests must also pass on a busy server2); start each group at once and record the load average every minute while rows run, reporting minimum, maximum and median per group. Keep default Linux two-row concurrency and derived deadlines. Omit any outer slot wrapper, `--serial` and `--total-timeout`.

**Never pipe `checkpoints run` or `checkpoints wait` into `tee` or another command.** The detached executor inherits the pipe and holds it open, so the call hangs. Write to a file, then print it.

```bash
ids=$(cat "$ev/$group.ids")
test -n "$ids"
log="$ev/$group.log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --expected-source-sha "$pin" \
  --strict-source --analyzers --max-wait 60s > "$log" 2>&1 < /dev/null || rc=$?
cat "$log"
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
printf 'run=%s exit=%s\n' "$run" "$rc"
```

Exit 75 means the same run needs another wait. Inspect its journal, executor and consoles between waits, and check every HEARTBEAT line for `red` as well as `failed`. Apply the stop rules above. For an ordinary test failure, keep waiting until all rows in this group have finished, then go on to the next group. Repeat only the wait while exit 75 persists.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s > "$log.wait" 2>&1 < /dev/null || rc=$?
cat "$log.wait" >> "$log"
tail -n 20 "$log.wait"
printf 'run=%s exit=%s\n' "$run" "$rc"
```

On a build failure or refusal, preserve the evidence below and end the attempt. On an ordinary test failure, preserve the evidence and continue. For each finished run set `report` to the original `.antiphon/checkpoints/<run>/report.json`. Copy the reports and each `rows/<id>/run.trx` into a fresh `pack` for that group in the original layout. Leave recorded paths intact. Validate each exact `id` against both copies.

```bash
args=(--expected-source-sha "$pin" --rows "$id")
if [[ "$id" == CP-invariants-* ]]; then
  args+=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" "${args[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack "${args[@]}"
```

Require strict clean source, verified builds with analyzers, exact filters and floors, and every required UID in fresh TRX. Explain any admitted placement skip by identity, count and exact reason from the pin's `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs`. Keep that check separate from the 69-entry expected-platform-skips digest.

### Required passing results

- In `CP-merge-subset-tests` explicitly report the **full** `DelegationDispatchRecoveryBoundaryTests` class by name with discovery and passing counts. Match every discovered case to a passing TRX result, zero skipped or missing. Name `C1153_Final_certificate_is_revalidated_under_lock(store-or-epoch-change)` separately. Include its `changed-generation` and `expired-proof` siblings.
- In `CP-cut-C2531HeldSyncDebtTests` report the **full** class with discovery and passing counts: all eight cases, zero skipped or missing, naming `InvalidRequest` separately. Impact run 157dc39a failed it.
- In `CP-cut-BootStallAttentionTests` report the **full** class with discovery and passing counts: all seven cases, zero skipped or missing, naming `C1151_Attention_describes_detection_and_resolution(past-ceiling)` separately. Impact run 157dc39a failed it.
- Name `TestTimingOperationLabelTests.C1620_EveryCallSiteOperationLabelIsKept` as passing in `CP-merge-subset-tests`. The **full** class must pass. This cut gives it no separate row because the selection already holds it whole.
- In `CP-invariants-antiphon.tests.invariants` name `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` as passing.
- In `CP-merge-subset-antiphon.resilience.tests` report the **full** `ResilienceOptionsAndTelemetryTests` class with discovery and passing counts, zero skipped or missing, naming `Retry_terminal_and_circuit_signals_are_exported_once` separately.
- In `CP-merge-subset-antiphon.tests.scripts` report the **full** `AppHostRestartTests` class with discovery and passing counts, zero missing, naming `An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once` separately. Attempt 13's second Linux run (task 3f2366b2) failed it on a clock tick; the pin contains the fix.
- In `CP-invariants-antiphon.gitinprocess.tests` report the **full** `GitInProcessAssemblyTests` class (three cases) with discovery and passing counts, naming `Mirror_holds_the_gitinprocess_tests` separately. It was attempt 14's only failure (task 4ac5b3dd).
- In `CP-cut-C0824WorkspaceSlotRehomeTests` and `CP-cut-C0824WorkspaceSlotResetTests` report the **full** classes with discovery and passing counts, zero skipped or missing. Windows discovers 36 and 48 cases and skips them all, because both classes are `[NativeLinuxOnly]`. This is their only proof at this pin.
- Report each extra `CP-cut-*` whole-class row with discovery and passing counts, zero failed or missing. `RcFailedFirstPlannerTests`, `ReleaseCutTests`, `SourceRevisionStampContractTests`, `AntiphonCliLauncherTests`, `RcFailureHistoryTests` and `AntiphonAppFixtureHostPathTests` failed Impact run 0c6601c5. `DelegateWatchScriptTests`, `LandNonCodeSkipTests`, `StagedHelperBuildTests` and `BuildOutputNestingTests` and the two `C0824WorkspaceSlot*` classes are named by the caller. `C2531HeldSyncDebtTests` and `BootStallAttentionTests` failed Impact run 157dc39a. `SlackResilienceTests` (14), `TelegramResilienceTests` (8) and `SettingOverridesApiTests` (15) are the attempt 16 rows. `C2607ImpactReleaseTests` (6), `RcImpactSelectedClassTests` (6) and `ExpectedPlatformSkipRosterTests` (3) are the attempt 17 rows. `PostLandEarlyWarningTests` (25) and `QualificationRestartTests` (51) are the attempt 18 rows. Give each skip by name with its reason.
- In the four `CP-cut-companion-*` rows require one executed and passed case each, zero skipped: `C2368_CheckpointOutputReleasesAndReusesSlot`, `C2368_ReferenceFolderIsATrackedLinuxDefault`, `C2368_TrackedReferenceFolderReachesSdk` and `C495_VersionAdvertisesLandV2`. They grant no Impact admission credit.
- In `CP-invariants-tests` require all six `PlanCheckpointClassSelectionGuardTests` cases, specifically `C2082_Repository_readers_belong_to_the_invariant_namespace`. Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with its limit of 15,000. Report the count if emitted. Label any independent file count separately.
- In that invariant row require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` and both `TestLaneCategoryGuardTests` cases `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- For Contracts require all three `CheckpointBoundedReaderTests` cases including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`, plus `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` and `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`.
- Name `C1385_RegistryMatchesNarrowGraph` with its elapsed time against its 45 s and 77 s limits. Name `CP-merge-subset-antiphon.migrations.tests` and `CheckpointTempLifecycleTests.setup_failure_runs_teardown`, which both failed under load in task 780d3525 and passed alone.

### Evidence and reporting

Report all 63 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give group startup and wall times, builds and slot waits. Flag any group over 30 minutes. Compare with earlier Linux groups: main 826.5 s with 18 rows and other 603.7 s with 35 rows (attempt 14, task 4ac5b3dd). Record the one-minute load average every minute while rows run. Report minimum, maximum and median per group.

On failure, separate failed, interrupted, unexecuted and unproven green rows. A failed report certifies no rows. For a failed multi-project group use the original independent project reports for any valid proof, with the same checks. The one recovery run per failed group is the only rerun.

Preserve each failure in the final report itself before releasing the workspace. Copy the failing row's console, TRX and reports into the full task report, or push them to `feat/card-task-a867bab6-evidence` and give its name and full SHA. Include verbatim failure output, the failing TRX records with stacks and counters, and the associated group and project report entries. Include run IDs, exact paths, SHA-256 checksums and unedited CHECKPOINT and CHECKPOINT-TIMING lines. State which artifacts were never emitted. Omit secrets and identify any necessary redactions. Keep generated files out of the task branch. Leave raw `.diag` logs over 25 MiB out of the archive. The evidence guard refuses some file names, so use `.txt` or `.xml.txt` names in the archive copy.

Preserve selector output, manifests, original reports, console logs, TRX, discovery inventories, checksums and timing lines. Keep raw diagnostics and TSVs under `$ev`. Include TSV text as `.txt` in the transfer directory under the [evidence pack rules](../testing-and-build.md#evidence-pack-content-card-2126). Index and guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Return archive path, size, SHA-256 and index path. Copy those three into the report's first lines.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(C1514TaskLoadWindowTests*)\|(Card1277PtyHostFixtureTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(RepoToplevelFidelityTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 30 merge subset | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*.Invariants/*/*` | 11 RepositoryInvariant | 0 failed | 1 | 12 | false | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(LandGraphEvaluationTests*)\|(LandRefusalDeliveryWitnessTests*)\|(LandingGitBatchingTests*)/*` | 32 merge subset | 0 failed | 104 | 10 | false | n/a |
| CP-cut-PostLandEarlyWarningTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/PostLandEarlyWarningTests/*` | Commits since ac430b21 | 0 failed | 25 | 8 | false | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/(AgentTaskLandNotificationRecoveryTests*)/*` | 31 merge subset | 0 failed | 32 | 5 | false | n/a |
| CP-cut-C2531HeldSyncDebtTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/C2531HeldSyncDebtTests/*` | Impact 157dc39a failure fix | 0 failed | 8 | 5 | false | n/a |
| CP-cut-AntiphonCliLauncherTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/AntiphonCliLauncherTests/*` | Impact 0c6601c5 failure fix | 0 failed | 42 | 5 | false | n/a |
| CP-cut-LandNonCodeSkipTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/LandNonCodeSkipTests/*` | Brief extra | 0 failed | 69 | 5 | false | n/a |
| CP-cut-C2607ImpactReleaseTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/C2607ImpactReleaseTests/*` | Commits since 5e425c31 | 0 failed | 6 | 5 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 36 merge subset | 0 failed | 2 | 3 | false | n/a |
| CP-cut-BootStallAttentionTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/BootStallAttentionTests/*` | Impact 157dc39a failure fix | 0 failed | 7 | 3 | false | n/a |
| CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 37 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 38 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 39 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C495_VersionAdvertisesLandV2 | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 40 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-RcFailedFirstPlannerTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/RcFailedFirstPlannerTests/*` | Impact 0c6601c5 failure fix | 0 failed | 2 | 3 | false | n/a |
| CP-cut-ReleaseCutTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/ReleaseCutTests/*` | Impact 0c6601c5 failure fix | 0 failed | 9 | 3 | false | n/a |
| CP-cut-SourceRevisionStampContractTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/SourceRevisionStampContractTests/*` | Impact 0c6601c5 failure fix | 0 failed | 11 | 3 | false | n/a |
| CP-cut-StagedHelperBuildTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/StagedHelperBuildTests/*` | Brief extra | 0 failed | 3 | 3 | false | n/a |
| CP-cut-BuildOutputNestingTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/BuildOutputNestingTests/*` | Brief extra | 0 failed | 8 | 3 | false | n/a |
| CP-cut-RcImpactSelectedClassTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/RcImpactSelectedClassTests/*` | Commits since 5e425c31 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-ExpectedPlatformSkipRosterTests | cut | tests/Antiphon.Tests -> bin-cut18-antiphon-tests/ | main | `/*/*/ExpectedPlatformSkipRosterTests/*` | Commits since 5e425c31 | 0 failed | 3 | 3 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut18-antiphon-e2e/ | other | `/*/*/(ContractSnapshotTests*)/*` | 13 merge subset | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut18-antiphon-migrations-tests/ | other | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 16 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut18-antiphon-server-persistence-tests/ | other | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 24 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut18-antiphon-tests-checkpoints-contracts/ | other | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 34 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-cut-QualificationRestartTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut18-antiphon-tests-scripts/ | other | `/*/*/QualificationRestartTests/*` | Commits since ac430b21 | 0 failed | 51 | 8 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut18-antiphon-tests-invariants/ | other | `/*/*.Invariants/*/*` | 10 RepositoryInvariant | 0 failed | 1 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotResetTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut18-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotResetTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 45 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut18-antiphon-server-hosting-tests/ | other | `/*/*/(SessionQueueAbandonTests*)/*` | 20 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut18-antiphon-server-phonehome-tests/ | other | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 25 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut18-antiphon-server-sessionqueue-tests/ | other | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 27 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut18-antiphon-agents-pty-tests/ | other | `/*/*/(ProcessSpawnLimitTests*)/*` | 12 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut18-antiphon-messaging-tests/ | other | `/*/*/(InboxConversationMigrationTests*)/*` | 15 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut18-antiphon-resilience-tests/ | other | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 17 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut18-antiphon-server-agenttui-tests/ | other | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 18 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut18-antiphon-server-git-tests/ | other | `/*/*/(GitIndexLockTests*)/*` | 19 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut18-antiphon-server-receiptscan-tests/ | other | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 26 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | cut | tests/Antiphon.Server.TaskProgress.Tests -> bin-cut18-antiphon-server-taskprogress-tests/ | other | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | 28 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut18-antiphon-sessionrunner-tests/ | other | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 29 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut18-antiphon-tests-scripts/ | other | `/*/*/(AppHostRestartTests*)/*` | 35 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut18-antiphon-gitinprocess-tests/ | other | `/*/*/(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | 14 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-1 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut18-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 21 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-2 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut18-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 22 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-3 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut18-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandReceiptTests*)/*` | 23 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-cut-DelegateWatchScriptTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut18-antiphon-tests-scripts/ | other | `/*/*/DelegateWatchScriptTests/*` | Brief extra | 0 failed | 24 | 5 | false | n/a |
| CP-cut-C0824WorkspaceSlotRehomeTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut18-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotRehomeTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 21 | 5 | false | n/a |
| CP-cut-SettingOverridesApiTests | cut | tests/Antiphon.Server.ApiSettings.Tests -> bin-cut18-antiphon-server-apisettings-tests/ | other | `/*/*/SettingOverridesApiTests/*` | Commits since 6b8fcd0f | 0 failed | 15 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut18-antiphon-agents-pty-tests/ | other | `/*/*.Invariants/*/*` | 1 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut18-antiphon-e2e/ | other | `/*/*.Invariants/*/*` | 2 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut18-antiphon-gitinprocess-tests/ | other | `/*/*.Invariants/*/*` | 3 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut18-antiphon-markdownpdf-tests/ | other | `/*/*.Invariants/*/*` | 4 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut18-antiphon-messaging-tests/ | other | `/*/*.Invariants/*/*` | 5 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut18-antiphon-ptyhost-tests/ | other | `/*/*.Invariants/*/*` | 6 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut18-antiphon-resilience-tests/ | other | `/*/*.Invariants/*/*` | 7 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut18-antiphon-server-git-tests/ | other | `/*/*.Invariants/*/*` | 8 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut18-antiphon-sessionrunner-tests/ | other | `/*/*.Invariants/*/*` | 9 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut18-antiphon-tests-checkpoints/ | other | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 33 merge subset | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut18-antiphon-tests-checkpoints-contracts/ | other | `/*/*/CheckpointContractDependencyTests/*` | Impact script host dependency | 0 failed | 1 | 3 | false | n/a |
| CP-cut-RcFailureHistoryTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut18-antiphon-tests-scripts/ | other | `/*/*/RcFailureHistoryTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-AntiphonAppFixtureHostPathTests | cut | tests/Antiphon.E2E -> bin-cut18-antiphon-e2e/ | other | `/*/*/AntiphonAppFixtureHostPathTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-SlackResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut18-antiphon-messaging-tests/ | other | `/*/*/SlackResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 14 | 3 | false | n/a |
| CP-cut-TelegramResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut18-antiphon-messaging-tests/ | other | `/*/*/TelegramResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 8 | 3 | false | n/a |
