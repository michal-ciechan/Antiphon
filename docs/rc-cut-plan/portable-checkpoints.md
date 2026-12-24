# Portable checkpoints for rc/2026-12-23, attempt 13

Run on native server2 Linux at `66d8be764b1712847543e94032723c8d3cf53ef2`. The plan commit is for handoff only. Keep HEAD pinned and use fresh proof throughout. Outside changes to this worktree or its evidence are unsupported and can invalidate the result.

## When to stop

- On an ordinary test failure, record it and **let the current group finish**. Report every failure in the group, preserve evidence and stop before the next group. This applies even if the first failure is in `DelegationDispatchRecoveryBoundaryTests`, `C2531HeldSyncDebtTests`, `BootStallAttentionTests` or `TestTimingOperationLabelTests`.
- Stop immediately on a refusal, build failure or invariant failure, including a failing RepositoryInvariant, an unleased operation, a source mismatch, missing host, incomplete discovery, missing required UID, invalid receipt or hard-linked esbuild refusal. If an owned checkpoint is active, use `scripts/antiphon checkpoints stop "$run"` and await its terminal result. This rule takes precedence over finishing a group.
- No recovery attempts, staging workarounds, cache changes, source repair, pushes, rc ref updates, qualification launches, tags, publication or promotion.

## Reproduce the selection

The [cut groups](../orchestration-loop.md#rc-cut-receipts) use all 37 portable rows from the 40-row merge subset. Windows owns the other three. The rows, filters and ordered digest regenerated at this pin equal attempt 12's. Attempt 12's Windows part failed (task b51e8cbc), so its Linux part never ran. The four `CP-cut-companion-*` rows (CARD-2691) cover one `Antiphon.Tests` case each that Impact admission requires. They run on the main group's warm build.

Four extra rows come from the fresh uncapped Impact selection at this pin. `CheckpointContractDependencyTests` checks the [script host dependency](../investigations/2026-12-23-why-missed-checkpoint-contracts-script-host.md) on the Contracts build. `C2531HeldSyncDebtTests` and `BootStallAttentionTests` failed Impact run 157dc39a. `TestTimingOperationLabelTests` failed attempt 10's Linux part (task ca2d2ff2). An earlier scouting run (task 780d3525) also failed `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree`, which runs in `CP-invariants-antiphon.tests.invariants`. Attempt 11's Linux part (task 64771e15) failed `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` in `CP-invariants-tests` on a stale generated index. The pin contains the regenerated index, and the strict merge preflight passed on it natively on Windows. The scouting run at attempt 12's pin (task a6bcc548) failed `ResilienceOptionsAndTelemetryTests.Retry_terminal_and_circuit_signals_are_exported_once` in `CP-merge-subset-antiphon.resilience.tests`. The pin contains the fix (commit bfed91ef9c).

Use Bash at the worktree root. Set `plan_sha` to the caller's full plan SHA before the block. Read that commit through Git without checking it out. Use Node for data scripts.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=66d8be764b1712847543e94032723c8d3cf53ef2
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END {exit bad}'
git fetch origin refs/heads/feat/card-task-8a175595
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
test "$(git rev-parse "$plan_sha^")" = "$pin"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut13-linux-XXXXXXXX")
export ev pin
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
scripts/antiphon impacted-classes --merge-subset --range "$base..$pin" --json > "$ev/merge-subset.json"
node <<'NODE'
const fs = require('node:fs')
const assert = require('node:assert/strict')
const sha = data => require('node:crypto').createHash('sha256').update(data).digest('hex')
const dir = process.env.ev + '/'
const selection = JSON.parse(fs.readFileSync(dir + 'merge-subset.json'))
assert(selection.ok && selection.migrations)
assert.equal(selection.windowsFilters.length, 3)
const {entries} = JSON.parse(fs.readFileSync('tests/expected-platform-skips.json'))
const roster = entries.map(e => [e.platform, e.test, e.reasonClass?.trim() || 'platform', e.reasonPrefix]
  .join('\n')).sort().join('\n')
assert.equal(entries.length, 68)
assert.equal(sha(roster), 'b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de')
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
assert.equal(selected.length, 37)
assert.equal(new Set(rows.map(r => r.id)).size, 41)
assert.equal(new Set(rows.map(r => r.project)).size, 22)
assert.equal(tsv(selected), tsv(selection.filters))
assert.equal(sha(tsv(selected)), 'f9be9c57625e5d3a4fa455303b4e1bfb9465cc269d447d93707ef3bb779a3a50')
assert.equal(sha(tsv(rows)), '75d5914683f3c400f1fa3fe6386c78f5052b98ccb30546dad2b4d815bb8db046')
fs.writeFileSync(dir+'rows.tsv', tsv(selected))
fs.writeFileSync(dir+'manifest-rows.tsv', tsv(rows))
for (const [group,count] of [['main',13],['other',28]]) {
  const batch = rows.filter(r => r.group === group)
  assert.equal(batch.length, count)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  fs.writeFileSync(dir+group+'.ids', batch.map(r => r.id).join(',')+'\n')
}
console.log('Verified portable rows, execution order, two groups and expected skips')
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut13-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" > "$ev/import.log" 2>&1 < /dev/null
cat "$ev/import.log"
sha256sum "$manifest" | tee "$ev/manifest-sha256.txt"
```

Compare the imported IDs, project mappings, filters, minimums, estimates and nonserial settings with the table. The migration rule sets the main subset estimate to 60 minutes and produces a 180-minute timeout advisory. The main invariant estimate of 12 minutes is carried over from attempt 11, whose row took 286 s on Linux. Measure this cut independently. Covers numbers give original selector order. TSVs contain ID, project and unescaped filter separated by tabs, UTF-8 without BOM with LF after each row.

## Prepare each group

Run the thirteen main rows first. Start preparation of the other 28 only after the main run passes and validates. Keep the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723) in this worktree with warm native `bin/` and `obj/`, a single build at a time, separate slot leases for direct drivers and isolated test runners. Capture wall times, slot grants and build logs. Keep all evidence inside the assigned worktree. Place scratch evidence under `$ev` and original runs in `.antiphon/checkpoints/`.

Before second-group discovery, prepare E2E. If dependencies are absent use `scripts/antiphon build-slot --label cut13-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut13-client-build -- npm --prefix client run build`.

Capture source-verified compiled TUnit discovery for each project with an invariant in the group and for Contracts in the second group. In the first group also capture discovery for `tests/Antiphon.Tests` and keep the complete case lists of `DelegationDispatchRecoveryBoundaryTests`, `C2531HeldSyncDebtTests`, `BootStallAttentionTests` and `TestTimingOperationLabelTests`, plus the four companion cases. In the second group also keep the case lists of `AppHostRestartTests` and `AgentContextContractTests`. Set `project` to the corresponding table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut13-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut13-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

The nonempty Contracts host must come from the build before the rows run. Preserve its path, hash and build log. Never stage it manually.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to read complete multiline records. Retain assembly and diagnostic hashes. For each of the 11 namespace rows, match `/*/*.Invariants/*/*` in its project, confirm the namespace ends in `.Invariants` and require the same membership as the `RepositoryInvariant` category. Reject duplicates, mismatches and empty selections. Set `inventory` to the group's JSON file with `sourceSha` and a `rows` array of `id`, `project`, `filter` and expanded `uids`. Separately retain the full discovered case lists named above and the required Contracts cases.

## Execute and validate

Use `group=main` first. Use `group=other` only after the first group passes the checks below. Let the scheduler lease each build and carry its lease into its first row where applicable. Before each group, wait for the quiet host described in the goal. Keep default Linux two-row concurrency and derived deadlines. Omit any outer slot wrapper, `--serial` and `--total-timeout`.

**Never pipe `checkpoints run` or `checkpoints wait` into `tee` or another command.** The detached executor inherits the pipe and holds it open, so the call hangs (tasks ca2d2ff2 and 780d3525). Write to a file, then print it.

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

Exit 75 means the same run needs another wait. Inspect its journal, executor and consoles between waits, and check every HEARTBEAT line for `red` as well as `failed`. Apply the stop rules above. For an ordinary test failure, keep waiting until all rows in this group have finished. Repeat only the wait while exit 75 persists.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s > "$log.wait" 2>&1 < /dev/null || rc=$?
cat "$log.wait" >> "$log"
tail -n 20 "$log.wait"
printf 'run=%s exit=%s\n' "$run" "$rc"
```

On any terminal failure, preserve the evidence below and end the attempt. For a successful run set `report` to the original `.antiphon/checkpoints/<run>/report.json`. Copy the reports and each `rows/<id>/run.trx` into a fresh `pack` for that group in the original layout. Leave recorded paths intact. Validate each exact `id` against both copies.

```bash
args=(--expected-source-sha "$pin" --rows "$id")
if [[ "$id" == CP-invariants-* ]]; then
  args+=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" "${args[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack "${args[@]}"
```

Require strict clean source, verified builds with analyzers, exact filters and floors, and every required UID in fresh TRX. Explain any admitted placement skip by identity, count and exact reason from the pin's `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs`. Keep that check separate from the 68-entry expected-platform-skips digest.

### Required passing results

- In `CP-merge-subset-tests` explicitly report the **full** `DelegationDispatchRecoveryBoundaryTests` class by name with discovery and passing counts. Match every discovered case to a passing TRX result, zero skipped or missing. Name `C1153_Final_certificate_is_revalidated_under_lock(store-or-epoch-change)` separately. Include its `changed-generation` and `expired-proof` siblings.
- In `CP-cut-C2531HeldSyncDebtTests` report the **full** class with discovery and passing counts: all eight cases, zero skipped or missing, naming `InvalidRequest` separately. Impact run 157dc39a failed it.
- In `CP-cut-BootStallAttentionTests` report the **full** class with discovery and passing counts: all seven cases, zero skipped or missing, naming `C1151_Attention_describes_detection_and_resolution(past-ceiling)` separately. Impact run 157dc39a failed it.
- In `CP-cut-TestTimingOperationLabelTests` report the **full** class with discovery and passing counts: both cases, zero skipped or missing, naming `C1620_EveryCallSiteOperationLabelIsKept` separately. Attempt 10's Linux part failed it. Attempt 11's stopped before this row. The class also runs in `CP-merge-subset-tests` and must pass there too.
- In `CP-invariants-antiphon.tests.invariants` name `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` as passing. The scouting run failed it.
- In `CP-merge-subset-antiphon.resilience.tests` report the **full** `ResilienceOptionsAndTelemetryTests` class with discovery and passing counts, zero skipped or missing, naming `Retry_terminal_and_circuit_signals_are_exported_once` separately. Scouting task a6bcc548 failed it.
- In `CP-merge-subset-antiphon.tests.scripts` report the **full** `AppHostRestartTests` class with discovery and passing counts, zero missing.
- In the four `CP-cut-companion-*` rows require one executed and passed case each, zero skipped: `C2368_CheckpointOutputReleasesAndReusesSlot`, `C2368_ReferenceFolderIsATrackedLinuxDefault`, `C2368_TrackedReferenceFolderReachesSdk` and `C495_VersionAdvertisesLandV2`. They come from CARD-2691 and grant no Impact admission credit.
- In `CP-invariants-tests` require all six `PlanCheckpointClassSelectionGuardTests` cases, specifically `C2082_Repository_readers_belong_to_the_invariant_namespace`. Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with its limit of 15,000. Report the count if emitted. Label any independent file count separately.
- In that invariant row require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` (attempt 11's Linux failure, task 64771e15) and both `TestLaneCategoryGuardTests` cases `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- For Contracts require all three `CheckpointBoundedReaderTests` cases including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`, plus `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` and the extra `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`.

### Evidence and reporting

Report all 41 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give group startup and wall times, builds and slot waits. Flag any group over 30 minutes. Compare with earlier Linux groups: main 942.95 s and other 627.2 s (scouting task a6bcc548, the same 41 rows at attempt 12's pin).

On failure, separate failed, interrupted, unexecuted and unproven green rows. A failed report certifies no rows. For a failed multi-project group use the original independent project reports for any valid proof, with the same checks. No reruns.

**Preserve each failure in the final report itself before releasing the workspace.** Copy the failing row's console, TRX and reports into the full task report. Include verbatim failure output, the failing TRX records with stacks and counters, and the associated group and project report entries for every failure in the delivered reply, or push them to an evidence branch and give its name and SHA. Include run IDs, exact paths, SHA-256 checksums and unedited CHECKPOINT and CHECKPOINT-TIMING lines. State which artifacts were never emitted. Omit secrets and identify any necessary redactions. Workspace reuse can erase the files behind local paths. Keep generated files out of the task branch.

Preserve selector output, manifests, original reports, console logs, TRX, discovery inventories, checksums and timing lines. Keep raw diagnostics and TSVs under `$ev`. Include TSV text as `.txt` in the transfer directory under the [evidence pack rules](../testing-and-build.md#evidence-pack-content-card-2126). Index and guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Return archive path, size, SHA-256 and index path.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(C1514TaskLoadWindowTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 26 merge subset | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*.Invariants/*/*` | 11 RepositoryInvariant | 0 failed | 1 | 12 | false | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 28 merge subset | 0 failed | 104 | 10 | false | n/a |
| CP-merge-subset-tests-land-3 | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | 29 merge subset | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 27 merge subset | 0 failed | 32 | 5 | false | n/a |
| CP-cut-C2531HeldSyncDebtTests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/C2531HeldSyncDebtTests/*` | Impact failure fix | 0 failed | 8 | 5 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 33 merge subset | 0 failed | 2 | 3 | false | n/a |
| CP-cut-BootStallAttentionTests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/BootStallAttentionTests/*` | Impact failure fix | 0 failed | 7 | 3 | false | n/a |
| CP-cut-TestTimingOperationLabelTests | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/TestTimingOperationLabelTests/*` | Attempt 10 Linux failure fix | 0 failed | 2 | 3 | false | n/a |
| CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 34 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 35 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 36 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C495_VersionAdvertisesLandV2 | cut | tests/Antiphon.Tests -> bin-cut13-antiphon-tests/ | main | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 37 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut13-antiphon-e2e/ | other | `/*/*/(ContractSnapshotTests*)/*` | 13 merge subset | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut13-antiphon-migrations-tests/ | other | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 15 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut13-antiphon-server-persistence-tests/ | other | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 20 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut13-antiphon-tests-checkpoints-contracts/ | other | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 31 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut13-antiphon-tests-invariants/ | other | `/*/*.Invariants/*/*` | 10 RepositoryInvariant | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut13-antiphon-server-hosting-tests/ | other | `/*/*/(SessionQueueAbandonTests*)/*` | 19 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut13-antiphon-server-phonehome-tests/ | other | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 21 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut13-antiphon-server-sessionqueue-tests/ | other | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 23 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut13-antiphon-agents-pty-tests/ | other | `/*/*/(ProcessSpawnLimitTests*)/*` | 12 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut13-antiphon-messaging-tests/ | other | `/*/*/(InboxConversationMigrationTests*)/*` | 14 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut13-antiphon-resilience-tests/ | other | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 16 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut13-antiphon-server-agenttui-tests/ | other | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 17 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut13-antiphon-server-git-tests/ | other | `/*/*/(GitIndexLockTests*)/*` | 18 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut13-antiphon-server-receiptscan-tests/ | other | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 22 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | cut | tests/Antiphon.Server.TaskProgress.Tests -> bin-cut13-antiphon-server-taskprogress-tests/ | other | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | 24 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut13-antiphon-sessionrunner-tests/ | other | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 25 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut13-antiphon-tests-scripts/ | other | `/*/*/(AppHostRestartTests*)/*` | 32 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut13-antiphon-agents-pty-tests/ | other | `/*/*.Invariants/*/*` | 1 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut13-antiphon-e2e/ | other | `/*/*.Invariants/*/*` | 2 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut13-antiphon-gitinprocess-tests/ | other | `/*/*.Invariants/*/*` | 3 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut13-antiphon-markdownpdf-tests/ | other | `/*/*.Invariants/*/*` | 4 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut13-antiphon-messaging-tests/ | other | `/*/*.Invariants/*/*` | 5 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut13-antiphon-ptyhost-tests/ | other | `/*/*.Invariants/*/*` | 6 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut13-antiphon-resilience-tests/ | other | `/*/*.Invariants/*/*` | 7 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut13-antiphon-server-git-tests/ | other | `/*/*.Invariants/*/*` | 8 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut13-antiphon-sessionrunner-tests/ | other | `/*/*.Invariants/*/*` | 9 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut13-antiphon-tests-checkpoints/ | other | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 30 merge subset | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut13-antiphon-tests-checkpoints-contracts/ | other | `/*/*/CheckpointContractDependencyTests/*` | Impact script host dependency | 0 failed | 1 | 3 | false | n/a |
