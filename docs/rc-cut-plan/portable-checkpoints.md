# Portable checkpoints for rc/2026-12-28

Run on native server2 Linux at `0a8cb3d3633ca42e44b56d81f755204215a7cae8`. The plan commit is for handoff only. Keep HEAD pinned and use fresh proof throughout. Outside changes to this worktree or its evidence are unsupported and can invalidate the result.

## What changed since the fifth pin

The starting plan is the later plan of the cut of `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`: `feat/card-task-98b0a5f4-plan` at `bcf998c0fdc984ffe2c81964a64a81de76d466a1` (109 rows: main 36, other 73; the two message-queue pty rows already removed). That tip is later than `feat/card-task-79046c0d-plan` at `6b6cf15dcf2f77b81d44ac6e71b83680ac5ea974`. This pin `0a8cb3d3633ca42e44b56d81f755204215a7cae8` is master `f2cec00adf40d755e7969a5168cd32823ee8c8f2` merged with `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. Its tree is master's tree. Comparison base is `746d22b4e9ce137f221df0728e0d6b0e5e4abde9` (731 commits). No carry. The merge subset was regenerated for `746d22b4e9ce137f221df0728e0d6b0e5e4abde9..0a8cb3d3633ca42e44b56d81f755204215a7cae8`. No previous digest was copied.

The selector now emits 46 portable rows and 6 Windows rows. `migrations` is true. Selector digest `8c5c08b296f86d08ff609f5cba30076f2c4bac42db56bcc7314d74acf2c43630`. Expected-platform-skips grew from 70 entries to 119. Digest `328e847b06476f1a672aaf22fa6332280c371772777bdb73ef284a79b58b3bcf`. Execution-order digest `48667c34e576911e8a06af87ccba2a24f694e16d9acf8eec0a8f4aa856becc4e`.

Dropped rows, class gone:

- `CP-cut-StagedHelperBuildTests`. `StagedHelperBuildTests` is gone. `StagedHelperGuardTests` lives in `tests/Antiphon.Tests.Invariants` and the invariant row already holds that namespace.

Every other fifth-pin row is kept. A row is dropped only when its class is gone. Classes that moved projects keep their row and take the project that now compiles them:

- `CP-cut-ExpectationDirectDeliveryTests tests/Antiphon.Tests -> tests/Antiphon.Server.Expectations.Tests`
- `CP-cut-BootStallAttentionTests tests/Antiphon.Tests -> tests/Antiphon.Server.Attention.Tests`
- `CP-cut-RunSchedulerTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointSlotContractTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointReadStallWitnessTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-PlanCoverageCommandTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointAdmissionBudgetTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-TimeoutTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-TimingJournalTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointAdmissionContractTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointExecutorLogTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`
- `CP-cut-CheckpointReceiptStallBudgetTests tests/Antiphon.Tests.Checkpoints -> tests/Antiphon.Tests`

Selector filter changes (the row stays; the filter is the regenerated one):

- `CP-merge-subset-tests` drops `AttentionServiceTests`, `C1514TaskLoadWindowTests`, `ExpectationDebtTests`, `RepoToplevelFidelityTests` and `UnmarkedWaitingContractTests`. It gains `C0824WorkspaceSlotRoleGateTests`, `Card1761RunnerReadPollTests`, `OperatorShutdownEndpointTests`, `PhoneHomeRestartResumeTests` and `RepositoryMutationLeaseTests`. Floor stays 41. Estimate stays 60 because `migrations` is true.
- `CP-merge-subset-antiphon.migrations.tests` drops `RestrictCapabilityScopeDeleteMigrationTests` (class gone) and gains `DatabaseReleaseMigrationTests`. That is the persistence row of `AddDatabaseReleaseStamp`. No extra row.
- `CP-merge-subset-antiphon.server.persistence.tests` is unchanged. It does not hold `RequestedModelAliasAgentIndexTests`.
- `CP-merge-subset-sessionrunner` drops `RunnerCapabilitiesTests` and gains `C0824WorkspaceSlotCustodyTests`. The whole-class custody row stays. Estimate moves from 5 to 15 because custody joins the row.
- `CP-merge-subset-antiphon.tests.scripts` gains `AppHostRestartTests`. The whole-class row stays. Estimate moves from 5 to 15.
- `CP-merge-subset-e2e` gains `LandDeliveryFixtureProbeTests`. Estimate moves from 10 to 20.
- `CP-merge-subset-antiphon.tests.checkpoints` gains `C1307CliCancellationTests`. Estimate moves from 3 to 5. Floor stays 10.
- `CP-merge-subset-antiphon.tests.checkpoints.contracts` gains `CheckpointCleanSourceBuildContractTests`, `CheckpointColdBuildTests`, `CheckpointCrossShaParityTests`, `CheckpointRepeatBuildIsolationTests`, `CheckpointScriptedBuildFidelityTests` and `CheckpointTrackedBaselineBuildContractTests`. Estimate moves from 10 to 30.

New selector rows, because the class or the invariant namespace now has its own project:

- `CP-invariants-antiphon.serverstack.tests` and `CP-invariants-antiphon.tests.tui`. Fourteen namespace rows, not twelve.
- `CP-merge-subset-antiphon.server.attention.tests` (`AttentionServiceTests`).
- `CP-merge-subset-antiphon.server.expectations.tests` (`ExpectationDebtTests`).
- `CP-merge-subset-antiphon.server.hostload.tests` (`C1514TaskLoadWindowTests`).
- `CP-merge-subset-antiphon.serverstack.tests` (`LinuxSharedCompilerPolicyTests`).
- `CP-merge-subset-RemoteScriptContractTests`, the five deploy methods only.

Whole-class rows added. The selection does not hold them:

- Persistence of a new migration: `RequestedModelAliasAgentIndexTests` (the partial index of `AddAgentTaskAliasHistoryIndex`). `DatabaseReleaseMigrationTests` is already in the migrations row. No migration test class was added for `AddTranscriptQueueDuplicateChecks`.
- Session runner, Unit: `C395DirectSlotLaunchGateTests`.
- Release tools, Unit: `QualificationRefusalLinesTests` and `WindowsSuiteFilterTests`.

Not added. The Impact run does the wide testing. A separate Linux run follows for Linux-only classes and the Integration lane:

- Linux-only: `LinuxStatLayoutTests`. `SlotResetHolderScanTests` is Linux-only and Integration.
- Integration: `BusySessionGateTests`, `NamedSlotColdResetTests`, `C2742OverflowRecoveryTests`, `C2785RefusedReEnterTests`, `LandNotificationRescanStampTests`, `AgentTaskLandBuildWorktreeTests`, `AgentTaskLandSweepTests`, `QualificationTimingCaptureTests`, `DatabaseReleaseBootTests`, `RetentionEvidenceOwnerQueryTests`.
- `RunnerCapabilitiesTests` left the session-runner bundle. The range did not add it, so it gets no new row.
- `DatabaseReleaseTests` is the stamp helper. The migration row already holds `DatabaseReleaseMigrationTests`.
- `C1609PublicationRaceTests` is volume-retirement publication, not a release-tool, landing, message-queue or session-runner class.

119 rows: main 43, other 76, 30 projects. Checkpoint outputs are `bin-cut28-*`. The four `CP-cut-companion-*` rows stay on the main group's warm build and earn no Impact admission credit. Windows owns 6 rows: `CP-merge-windows-e2e`, `CP-merge-windows-antiphon.operatorcli.tests`, `CP-merge-windows-antiphon.serverstack.tests`, `CP-merge-windows-tests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts-AnchoredPathDeleteWitnessTests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts`.

## When to stop

- On an ordinary test failure, including a failing RepositoryInvariant test or a missing required UID, record it and let the current group finish, then run the other group too, so one attempt shows every failure. The cut is still RED if anything failed. Say so in the first line and certify nothing beyond what the tool certifies.
- Stop immediately only on a build failure, a refusal, a source mismatch, a missing host, an unleased operation, an invalid required proof or a hard-linked esbuild refusal. If an owned checkpoint is active, use `scripts/antiphon checkpoints stop "$run"` and await its terminal result.
- After both groups have ended, make exactly one recovery run for all outstanding rows of the failed projects. One red row voids the receipts of its whole project report ([rc cut receipts](../orchestration-loop.md#rc-cut-receipts), steps 2 and 3). Do not split that into several small recoveries. A second red is red. Never raise a timeout. List each failing test with its message and the load at the time. Exclude only a row that already has independent valid evidence at this pin. Do not rerun a project whose report validated.
- No source repair, cache or staging workaround, rc ref update, qualification launch, tag, publication or promotion. Push only the plan branch and, on failure, the evidence branch.

## Reproduce the selection

The [cut groups](../orchestration-loop.md#rc-cut-receipts) use all 46 portable rows from the merge subset. Windows owns the other 6: `CP-merge-windows-e2e`, `CP-merge-windows-antiphon.operatorcli.tests`, `CP-merge-windows-antiphon.serverstack.tests`, `CP-merge-windows-tests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts-AnchoredPathDeleteWitnessTests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts`. The four `CP-cut-companion-*` rows (CARD-2691) cover one `Antiphon.Tests` case each that Impact admission requires. They run on the main group's warm build and earn no Impact admission credit.

Use Bash at the worktree root. Set `plan_sha` to the caller's full plan SHA before the block: the plan commit on `feat/card-task-d78b520b-plan`. Its tree is the pin's tree plus this file. The branch tip above it is an empty commit whose message names the plan SHA, row counts and digests. Read that commit through Git without checking it out. Use Node for data scripts. Direct builds use native `bin/` and `obj/`. Checkpoint rows use the `bin-cut28-*` outputs in the table.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=0a8cb3d3633ca42e44b56d81f755204215a7cae8
base=746d22b4e9ce137f221df0728e0d6b0e5e4abde9
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END {exit bad}'
git fetch origin refs/heads/feat/card-task-d78b520b-plan
git merge-base --is-ancestor "$plan_sha" FETCH_HEAD
test "$(git diff --name-only "$pin" "$plan_sha")" = docs/rc-cut-plan/portable-checkpoints.md
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut28-linux-XXXXXXXX")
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
assert.equal(selection.windowsFilters.length, 6)
const {entries} = JSON.parse(fs.readFileSync('tests/expected-platform-skips.json'))
const roster = entries.map(e => [e.platform, e.test, e.reasonClass?.trim() || 'platform', e.reasonPrefix]
  .join('\n')).sort().join('\n')
assert.equal(entries.length, 119)
assert.equal(sha(roster), '328e847b06476f1a672aaf22fa6332280c371772777bdb73ef284a79b58b3bcf')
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
assert.equal(selected.length, 46)
assert.equal(new Set(rows.map(r => r.id)).size, 119)
assert.equal(new Set(rows.map(r => r.project)).size, 30)
assert.equal(tsv(selected), tsv(selection.filters))
assert.equal(sha(tsv(selected)), '8c5c08b296f86d08ff609f5cba30076f2c4bac42db56bcc7314d74acf2c43630')
assert.equal(sha(tsv(rows)), '48667c34e576911e8a06af87ccba2a24f694e16d9acf8eec0a8f4aa856becc4e')
fs.writeFileSync(dir+'rows.tsv', tsv(selected))
fs.writeFileSync(dir+'manifest-rows.tsv', tsv(rows))
for (const [group,count] of [['main',43],['other',76]]) {
  const batch = rows.filter(r => r.group === group)
  assert.equal(batch.length, count)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  fs.writeFileSync(dir+group+'.ids', batch.map(r => r.id).join(',')+'\n')
}
console.log('Verified portable rows, execution order, two groups and expected skips')
ENDNODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut28-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" > "$ev/import.log" 2>&1 < /dev/null
cat "$ev/import.log"
sha256sum "$manifest" | tee "$ev/manifest-sha256.txt"
```

Compare the imported IDs, project mappings, filters, minimums, estimates and nonserial settings with the table. The migration rule sets the main subset estimate to 60 minutes and produces a 180-minute timeout advisory. Covers numbers are the selector order. TSVs contain ID, project and unescaped filter separated by tabs, UTF-8 without BOM with LF after each row.

## Prepare each group

Run the 43 main rows first. Start the other 76 as soon as the main run has ended, with no pause between the groups, whether it was green or had ordinary test failures. Prepare the second group's discovery while the first group runs. A second build in this worktree is not allowed, so finish any discovery build before the first group's build starts, one build at a time, and keep the discovered inventories ready. The second group's preparation (client build, Chromium, discovery builds) may be done before the first group, one build at a time. Keep the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723) in this worktree with warm native `bin/` and `obj/` for direct builds, a single build at a time, separate slot leases for direct drivers and isolated test runners. Checkpoint rows use their table output and take their own slot. Capture wall times, slot grants and build logs. Keep all evidence inside the assigned worktree. Place scratch evidence under `$ev` and original runs in `.antiphon/checkpoints/`.

Before second-group discovery, prepare E2E. If Chromium is missing on the host, install it with the `playwright.ps1 install chromium` of the built E2E output, and report it. If dependencies are absent use `scripts/antiphon build-slot --label cut28-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut28-client-build -- npm --prefix client run build`.

Capture source-verified compiled TUnit discovery for each project with an invariant in the group and for Contracts in the second group. In the first group also capture discovery for `tests/Antiphon.Tests`. Keep the complete case lists of `DelegationDispatchRecoveryBoundaryTests`, `C2531HeldSyncDebtTests`, `TestTimingOperationLabelTests`, `RcFailedFirstPlannerTests`, `ReleaseCutTests`, `SourceRevisionStampContractTests`, `AntiphonCliLauncherTests`, `LandNonCodeSkipTests`, `BuildOutputNestingTests`, `C2607ImpactReleaseTests`, `RcImpactSelectedClassTests`, `ExpectedPlatformSkipRosterTests`, `PostLandEarlyWarningTests`, `SessionStateWarmupTests`, `SessionStatePinQueryTests`, `SessionReconciliationExitEvidenceTests`, `SessionReconciliationPolicyTests`, `QualificationHistoryTests`, `ReleaseTagAllocatorTests`, `LandGeneratedArtifactTests`, `LandingProtocolHarnessTests`, plus the four companion cases and the classes that now compile in `tests/Antiphon.Tests`: `RunSchedulerTests`, `CheckpointSlotContractTests`, `CheckpointReadStallWitnessTests`, `PlanCoverageCommandTests`, `CheckpointAdmissionBudgetTests`, `TimeoutTests`, `TimingJournalTests`, `CheckpointAdmissionContractTests`, `CheckpointExecutorLogTests` and `CheckpointReceiptStallBudgetTests`. In the second group keep the case lists of `AppHostRestartTests`, `BootStallAttentionTests`, `DelegateWatchScriptTests`, `RcFailureHistoryTests`, `AntiphonAppFixtureHostPathTests`, `C0824WorkspaceSlotRehomeTests`, `C0824WorkspaceSlotResetTests`, `C0824WorkspaceSlotCustodyTests`, `GitInProcessAssemblyTests`, `AgentContextContractTests`, `QualificationRestartTests`, `DeliveryFailurePageTests`, `C2742RefundedTypingTests`, `C2742SwallowedEnterTests`, `C2742UnconfirmedTypingAlarmTests`, `SessionMessageQueueDeliveryVerificationTests`, `AbsentLaunchPolicyTests`, `ExitedTranscriptReleaseTests`, `ExitedSessionRetentionTests`, `ExpectationDirectDeliveryTests`, `RequestedModelAliasAgentIndexTests`, `C395DirectSlotLaunchGateTests`, `QualificationRefusalLinesTests`, `WindowsSuiteFilterTests` and the other `CP-cut-*` classes in that group. A class with constructor arguments shows them in its type name. Set `project` to the corresponding table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut28-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut28-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

The nonempty Contracts host must come from the build before the rows run. Preserve its path, hash and build log. Never stage it manually.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to read complete multiline records. Retain assembly and diagnostic hashes. For each namespace row, match `/*/*.Invariants/*/*` in its project, confirm the namespace ends in `.Invariants` and require the same membership as the `RepositoryInvariant` category. Reject duplicates, mismatches and empty selections. Set `inventory` to the group's JSON file with `sourceSha` and a `rows` array of `id`, `project`, `filter` and expanded `uids`. Separately retain the full discovered case lists named above and the required Contracts cases. `PostLandEarlyWarningTests` must discover 25 cases and `QualificationRestartTests` 51. If either count differs, stop before the groups and correct the plan minimum. Do not run a row whose floor cannot be met. A new row whose discovered count is below its floor gets the same correction before the groups run.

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

Require strict clean source, verified builds with analyzers, exact filters and floors, and every required UID in fresh TRX. Explain any admitted placement skip by identity, count and exact reason from the pin's `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs`. Keep that check separate from the 119-entry expected-platform-skips digest.

### Required passing results

- In `CP-cut-DelegationDispatchRecoveryBoundaryTests` explicitly report the **full** `DelegationDispatchRecoveryBoundaryTests` class by name with discovery and passing counts. Match every discovered case to a passing TRX result, zero skipped or missing. Name `C1153_Final_certificate_is_revalidated_under_lock(store-or-epoch-change)` separately. Include its `changed-generation` and `expired-proof` siblings. The selector method row covers only `C1149_C1150_Statement_budgets` and does not discharge the class.
- In `CP-cut-C2531HeldSyncDebtTests` report the **full** class with discovery and passing counts, zero skipped or missing, naming `InvalidRequest` and `ObservedSettlementStillRefuses` separately.
- In `CP-cut-BootStallAttentionTests` report the **full** class with discovery and passing counts, zero skipped or missing, naming `C1151_Attention_describes_detection_and_resolution(past-ceiling)` separately. The class now compiles in `tests/Antiphon.Server.Attention.Tests`.
- Name `TestTimingOperationLabelTests.C1620_EveryCallSiteOperationLabelIsKept` as passing in `CP-merge-subset-tests`. The **full** class must pass. This cut gives it no separate row because the selection already holds it whole.
- In `CP-invariants-antiphon.tests.invariants` name `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` as passing.
- In `CP-merge-subset-antiphon.resilience.tests` report the **full** `ResilienceOptionsAndTelemetryTests` class with discovery and passing counts, zero skipped or missing, naming `Retry_terminal_and_circuit_signals_are_exported_once` separately.
- In `CP-cut-AppHostRestartTests` report the **full** `AppHostRestartTests` class with discovery and passing counts, zero missing, naming `An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once` separately. The scripts subset also holds this class.
- In `CP-invariants-antiphon.gitinprocess.tests` require the namespace proof, and in `CP-merge-subset-antiphon.gitinprocess.tests` report the **full** `GitInProcessAssemblyTests` class (three cases) with discovery and passing counts, naming `Mirror_holds_the_gitinprocess_tests` separately.
- In `CP-cut-C0824WorkspaceSlotRehomeTests`, `CP-cut-C0824WorkspaceSlotResetTests` and `CP-cut-C0824WorkspaceSlotCustodyTests` report the **full** classes with discovery and passing counts, zero skipped or missing. Rehome and Reset are `[NativeLinuxOnly]`. Custody is also in the session-runner subset.
- Report each extra `CP-cut-*` whole-class row with discovery and passing counts, zero failed or missing. That includes the kept attempt-19 and fifth-pin rows and this cut's four additions. Give each skip by name with its reason. The two message-queue pty rows stay out.
- In the four `CP-cut-companion-*` rows require one executed and passed case each, zero skipped: `C2368_CheckpointOutputReleasesAndReusesSlot`, `C2368_ReferenceFolderIsATrackedLinuxDefault`, `C2368_TrackedReferenceFolderReachesSdk` and `C495_VersionAdvertisesLandV2`. They grant no Impact admission credit.
- In `CP-invariants-tests` require all six `PlanCheckpointClassSelectionGuardTests` cases, specifically `C2082_Repository_readers_belong_to_the_invariant_namespace`. Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with its limit of 15,000. Report the count if emitted.
- In that invariant row require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` and both `TestLaneCategoryGuardTests` cases `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- For Contracts require all three `CheckpointBoundedReaderTests` cases including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`, plus `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` and `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`. The Contracts host must be the nonempty file the discovery build produced.
- Name `C1385_RegistryMatchesNarrowGraph` with its elapsed time against its 45 s and 77 s limits. Name `CP-merge-subset-antiphon.migrations.tests` and `CheckpointTempLifecycleTests.setup_failure_runs_teardown`.

### Evidence and reporting

Report all 119 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give group startup and wall times, builds and slot waits. Flag any group over 30 minutes. Record the one-minute load average every minute while rows run. Report minimum, maximum and median per group.

On failure, separate failed, interrupted, unexecuted and unproven green rows. A failed report certifies no rows. For a failed multi-project group use the original independent project reports for any valid proof, with the same checks. The one recovery run for every outstanding row of the failed projects is the only rerun.

Preserve each failure in the final report itself before releasing the workspace. Copy the failing row's console, TRX and reports into the full task report, or push them to `feat/card-task-d78b520b-evidence` and give its name and full SHA. Include verbatim failure output, the failing TRX records with stacks and counters, and the associated group and project report entries. Include run IDs, exact paths, SHA-256 checksums and unedited CHECKPOINT and CHECKPOINT-TIMING lines. State which artifacts were never emitted. Omit secrets and identify any necessary redactions. Keep generated files out of the task branch. Leave raw `.diag` logs over 25 MiB out of the archive. The evidence guard refuses some file names, so use `.txt` or `.xml.txt` names in the archive copy.

Preserve selector output, manifests, original reports, console logs, TRX, discovery inventories, checksums and timing lines. Keep raw diagnostics and TSVs under `$ev`. Include TSV text as `.txt` in the transfer directory under the [evidence pack rules](../testing-and-build.md#evidence-pack-content-card-2126). Index and guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Return archive path, size, SHA-256 and index path. Copy those three into the report's first lines.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskMidTurnRefineTests*)\|(C0824WorkspaceSlotRoleGateTests*)\|(Card1277PtyHostFixtureTests*)\|(Card1761RunnerReadPollTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationTestServicesTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LandGraphEvaluationTests*)\|(LandRefusalDeliveryWitnessTests*)\|(LandingGitBatchingTests*)\|(LiveLaneEvidenceTests*)\|(LiveLaneExecutableTests*)\|(LiveLaneFingerprintTests*)\|(LiveLaneInventoryTests*)\|(LiveLaneIsolationTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(RepositoryMutationLeaseTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestDbFixtureLifecycleTests*)\|(TestSelectionTests*)\|(TestTimingOperationLabelTests*)/*` | 36 merge subset | 0 failed | 41 | 60 | false | n/a |
| CP-cut-AgentTaskServiceIntegrationTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/AgentTaskServiceIntegrationTests/*` | Fourth pin test repair | 0 failed | 88 | 20 | false | n/a |
| CP-cut-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/DelegationDispatchRecoveryBoundaryTests/*` | Whole class; selector keeps the statement-budget method | 0 failed | 70 | 15 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*.Invariants/*/*` | 14 merge subset | 0 failed | 1 | 12 | false | n/a |
| CP-cut-ReleaseTagAllocatorTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/ReleaseTagAllocatorTests/*` | Commits since de5b80e9 | 0 failed | 8 | 10 | false | n/a |
| CP-cut-SessionStateWarmupTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/SessionStateWarmupTests/*` | Commits since de5b80e9 | 0 failed | 26 | 10 | false | n/a |
| CP-cut-AgentSessionCancelledTurnTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/AgentSessionCancelledTurnTests/*` | Fourth pin test repair | 0 failed | 20 | 10 | false | n/a |
| CP-cut-PostLandEarlyWarningTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/PostLandEarlyWarningTests/*` | Commits since ac430b21 | 0 failed | 25 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotServerTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C0824WorkspaceSlotServerTests/*` | Fourth pin test repair | 0 failed | 18 | 8 | false | n/a |
| CP-cut-ReleasePublishTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/ReleasePublishTests/*` | Fourth pin test repair | 0 failed | 11 | 8 | false | n/a |
| CP-cut-AntiphonCliLauncherTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/AntiphonCliLauncherTests/*` | Impact 0c6601c5 failure fix | 0 failed | 42 | 5 | false | n/a |
| CP-cut-C2531HeldSyncDebtTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C2531HeldSyncDebtTests/*` | Impact 157dc39a failure fix | 0 failed | 9 | 5 | false | n/a |
| CP-cut-C2607ImpactReleaseTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C2607ImpactReleaseTests/*` | Commits since 5e425c31 | 0 failed | 6 | 5 | false | n/a |
| CP-cut-LandGeneratedArtifactTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/LandGeneratedArtifactTests/*` | Commits since de5b80e9 | 0 failed | 17 | 5 | false | n/a |
| CP-cut-LandingProtocolHarnessTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/LandingProtocolHarnessTests/*` | Commits since de5b80e9 | 0 failed | 9 | 5 | false | n/a |
| CP-cut-LandNonCodeSkipTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/LandNonCodeSkipTests/*` | Brief extra | 0 failed | 69 | 5 | false | n/a |
| CP-cut-TranscriptPromptSpanTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/TranscriptPromptSpanTests/*` | Fourth pin test repair | 0 failed | 11 | 5 | false | n/a |
| CP-cut-RunSchedulerTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/RunSchedulerTests/*` | Fourth pin test repair | 0 failed | 33 | 5 | false | n/a |
| CP-merge-subset-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | 41 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 42 merge subset | 0 failed | 2 | 3 | false | n/a |
| CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 43 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 44 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 45 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C495_VersionAdvertisesLandV2 | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 46 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-BuildOutputNestingTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/BuildOutputNestingTests/*` | Brief extra | 0 failed | 8 | 3 | false | n/a |
| CP-cut-ExpectedPlatformSkipRosterTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/ExpectedPlatformSkipRosterTests/*` | Commits since 5e425c31 | 0 failed | 3 | 3 | false | n/a |
| CP-cut-QualificationHistoryTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/QualificationHistoryTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-RcFailedFirstPlannerTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/RcFailedFirstPlannerTests/*` | Impact 0c6601c5 failure fix | 0 failed | 2 | 3 | false | n/a |
| CP-cut-RcImpactSelectedClassTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/RcImpactSelectedClassTests/*` | Commits since 5e425c31 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-ReleaseCutTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/ReleaseCutTests/*` | Impact 0c6601c5 failure fix | 0 failed | 9 | 3 | false | n/a |
| CP-cut-SessionReconciliationExitEvidenceTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/SessionReconciliationExitEvidenceTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-SessionReconciliationPolicyTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/SessionReconciliationPolicyTests/*` | Commits since de5b80e9 | 0 failed | 3 | 3 | false | n/a |
| CP-cut-SessionStatePinQueryTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/SessionStatePinQueryTests/*` | Commits since de5b80e9 | 0 failed | 5 | 3 | false | n/a |
| CP-cut-SourceRevisionStampContractTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/SourceRevisionStampContractTests/*` | Impact 0c6601c5 failure fix | 0 failed | 11 | 3 | false | n/a |
| CP-cut-CheckpointSlotContractTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointSlotContractTests/*` | Fourth pin test repair | 0 failed | 12 | 3 | false | n/a |
| CP-cut-CheckpointReadStallWitnessTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointReadStallWitnessTests/*` | Fourth pin test repair | 0 failed | 10 | 3 | false | n/a |
| CP-cut-PlanCoverageCommandTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/PlanCoverageCommandTests/*` | Fourth pin test repair | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointAdmissionBudgetTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointAdmissionBudgetTests/*` | Fourth pin test repair | 0 failed | 9 | 3 | false | n/a |
| CP-cut-TimeoutTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/TimeoutTests/*` | Fourth pin test repair | 0 failed | 9 | 3 | false | n/a |
| CP-cut-TimingJournalTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/TimingJournalTests/*` | Fourth pin test repair | 0 failed | 7 | 3 | false | n/a |
| CP-cut-CheckpointAdmissionContractTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointAdmissionContractTests/*` | Fourth pin test repair | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointExecutorLogTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointExecutorLogTests/*` | Fourth pin test repair | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointReceiptStallBudgetTests | cut | tests/Antiphon.Tests -> bin-cut28-antiphon-tests/ | main | `/*/*/CheckpointReceiptStallBudgetTests/*` | Fourth pin test repair | 0 failed | 5 | 3 | false | n/a |
| CP-merge-subset-antiphon.server.attention.tests | cut | tests/Antiphon.Server.Attention.Tests -> bin-cut28-antiphon-server-attention-tests/ | other | `/*/*/(AttentionServiceTests*)/*` | 22 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut28-antiphon-tests-checkpoints-contracts/ | other | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 38 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-merge-subset-RemoteScriptContractTests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28-antiphon-serverstack-tests/ | other | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | 40 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-cut-SessionMessageQueueDeliveryVerificationTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/SessionMessageQueueDeliveryVerificationTests/*` | Commits since de5b80e9 | 0 failed | 122 | 30 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut28-antiphon-e2e/ | other | `/*/*/(ContractSnapshotTests*)\|(LandDeliveryFixtureProbeTests*)/*` | 16 merge subset | 0 failed | 5 | 20 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 35 merge subset | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/(AppHostRestartTests*)\|(LiveLaneParityTests*)\|(LiveLaneProjectIsolationTests*)\|(LiveLaneStatusTests*)/*` | 39 merge subset | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut28-antiphon-migrations-tests/ | other | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(DatabaseReleaseMigrationTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(WholeMigrationHistoryTests*)/*` | 19 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut28-antiphon-server-persistence-tests/ | other | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 30 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut28-antiphon-tests-invariants/ | other | `/*/*.Invariants/*/*` | 12 merge subset | 0 failed | 1 | 8 | false | n/a |
| CP-cut-AbsentLaunchPolicyTests | cut | tests/Antiphon.Server.Boot.Tests -> bin-cut28-antiphon-server-boot-tests/ | other | `/*/*/AbsentLaunchPolicyTests/*` | Commits since de5b80e9 | 0 failed | 3 | 8 | false | n/a |
| CP-cut-AppHostRestartTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/AppHostRestartTests/*` | Left the scripts subset | 0 failed | 32 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotCustodyTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotCustodyTests/*` | Left the sessionrunner subset | 0 failed | 44 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotResetTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotResetTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 45 | 8 | false | n/a |
| CP-cut-CodexSubscriptionUsageProbeTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/CodexSubscriptionUsageProbeTests/*` | Commits since de5b80e9 | 0 failed | 22 | 8 | false | n/a |
| CP-cut-QualificationRestartTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/QualificationRestartTests/*` | Commits since ac430b21 | 0 failed | 51 | 8 | false | n/a |
| CP-cut-C1818GcOwnerRobustnessTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C1818GcOwnerRobustnessTests/*` | Fourth pin test repair | 0 failed | 10 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut28-antiphon-server-hosting-tests/ | other | `/*/*/(SessionQueueAbandonTests*)/*` | 26 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut28-antiphon-server-phonehome-tests/ | other | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 31 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 33 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut28-antiphon-agents-pty-tests/ | other | `/*/*/(LiveClaudeDeliveryWiringTests*)\|(LiveClaudeEvidenceWiringTests*)\|(LiveClaudeExecutableWiringTests*)\|(LiveClaudeIsolationWiringTests*)\|(LiveClaudeStartupWiringTests*)\|(ProcessSpawnLimitTests*)/*` | 15 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut28-antiphon-gitinprocess-tests/ | other | `/*/*/(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | 17 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut28-antiphon-messaging-tests/ | other | `/*/*/(InboxConversationMigrationTests*)/*` | 18 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut28-antiphon-resilience-tests/ | other | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 20 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut28-antiphon-server-agenttui-tests/ | other | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 21 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.expectations.tests | cut | tests/Antiphon.Server.Expectations.Tests -> bin-cut28-antiphon-server-expectations-tests/ | other | `/*/*/(ExpectationDebtTests*)/*` | 23 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut28-antiphon-server-git-tests/ | other | `/*/*/(GitIndexLockTests*)/*` | 24 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.hostload.tests | cut | tests/Antiphon.Server.HostLoad.Tests -> bin-cut28-antiphon-server-hostload-tests/ | other | `/*/*/(C1514TaskLoadWindowTests*)/*` | 25 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-1 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 27 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-2 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 28 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-3 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandReceiptTests*)/*` | 29 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut28-antiphon-server-receiptscan-tests/ | other | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 32 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.serverstack.tests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28-antiphon-serverstack-tests/ | other | `/*/*/(LinuxSharedCompilerPolicyTests*)/*` | 34 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut28-antiphon-tests-checkpoints/ | other | `/*/*/(C1307CliCancellationTests*)\|(CheckpointReceiptSafetyTests*)/*` | 37 merge subset | 0 failed | 10 | 5 | false | n/a |
| CP-cut-ExpectationDirectDeliveryTests | cut | tests/Antiphon.Server.Expectations.Tests -> bin-cut28-antiphon-server-expectations-tests/ | other | `/*/*/ExpectationDirectDeliveryTests/*` | Fourth pin test repair | 0 failed | 14 | 5 | false | n/a |
| CP-cut-AgentPinPublicationTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/AgentPinPublicationTests/*` | Commits since de5b80e9 | 0 failed | 8 | 5 | false | n/a |
| CP-cut-AgentTaskLandDispatchYieldTests | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28-antiphon-server-landdelivery-tests/ | other | `/*/*/AgentTaskLandDispatchYieldTests/*` | Commits since de5b80e9 | 0 failed | 6 | 5 | false | n/a |
| CP-cut-C0824WorkspaceSlotRehomeTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotRehomeTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 21 | 5 | false | n/a |
| CP-cut-C2541QuarantineAutoReleaseTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C2541QuarantineAutoReleaseTests/*` | Commits since de5b80e9 | 0 failed | 14 | 5 | false | n/a |
| CP-cut-C2682WarmRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C2682WarmRetentionTests/*` | Commits since de5b80e9 | 0 failed | 12 | 5 | false | n/a |
| CP-cut-DelegateWatchScriptTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/DelegateWatchScriptTests/*` | Brief extra | 0 failed | 24 | 5 | false | n/a |
| CP-cut-DeliveryFailurePageTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/DeliveryFailurePageTests/*` | Commits since de5b80e9 | 0 failed | 15 | 5 | false | n/a |
| CP-cut-ExitedSessionRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/ExitedSessionRetentionTests/*` | Commits since de5b80e9 | 0 failed | 10 | 5 | false | n/a |
| CP-cut-ExitedTranscriptReleaseTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/ExitedTranscriptReleaseTests/*` | Commits since de5b80e9 | 0 failed | 7 | 5 | false | n/a |
| CP-cut-SettingOverridesApiTests | cut | tests/Antiphon.Server.ApiSettings.Tests -> bin-cut28-antiphon-server-apisettings-tests/ | other | `/*/*/SettingOverridesApiTests/*` | Commits since 6b8fcd0f | 0 failed | 15 | 5 | false | n/a |
| CP-cut-RequestedModelAliasAgentIndexTests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut28-antiphon-server-persistence-tests/ | other | `/*/*/RequestedModelAliasAgentIndexTests/*` | Persistence of AddAgentTaskAliasHistoryIndex; selection lacks it | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut28-antiphon-agents-pty-tests/ | other | `/*/*.Invariants/*/*` | 1 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut28-antiphon-e2e/ | other | `/*/*.Invariants/*/*` | 2 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut28-antiphon-gitinprocess-tests/ | other | `/*/*.Invariants/*/*` | 3 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut28-antiphon-markdownpdf-tests/ | other | `/*/*.Invariants/*/*` | 4 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut28-antiphon-messaging-tests/ | other | `/*/*.Invariants/*/*` | 5 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut28-antiphon-ptyhost-tests/ | other | `/*/*.Invariants/*/*` | 6 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut28-antiphon-resilience-tests/ | other | `/*/*.Invariants/*/*` | 7 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut28-antiphon-server-git-tests/ | other | `/*/*.Invariants/*/*` | 8 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.serverstack.tests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28-antiphon-serverstack-tests/ | other | `/*/*.Invariants/*/*` | 9 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*.Invariants/*/*` | 10 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.assemblycensus | cut | tests/Antiphon.Tests.AssemblyCensus -> bin-cut28-antiphon-tests-assemblycensus/ | other | `/*/*.Invariants/*/*` | 11 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.tui | cut | tests/Antiphon.Tests.Tui -> bin-cut28-antiphon-tests-tui/ | other | `/*/*.Invariants/*/*` | 13 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-BootStallAttentionTests | cut | tests/Antiphon.Server.Attention.Tests -> bin-cut28-antiphon-server-attention-tests/ | other | `/*/*/BootStallAttentionTests/*` | Impact 157dc39a failure fix | 0 failed | 7 | 3 | false | n/a |
| CP-cut-AntiphonAppFixtureHostPathTests | cut | tests/Antiphon.E2E -> bin-cut28-antiphon-e2e/ | other | `/*/*/AntiphonAppFixtureHostPathTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2627AbandonedSlotScanTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C2627AbandonedSlotScanTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742RefundedTypingTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742RefundedTypingTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742SwallowedEnterTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742SwallowedEnterTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742UnconfirmedTypingAlarmTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742UnconfirmedTypingAlarmTests/*` | Commits since de5b80e9 | 0 failed | 5 | 3 | false | n/a |
| CP-cut-CandidateProbeRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/CandidateProbeRetentionTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut28-antiphon-tests-checkpoints-contracts/ | other | `/*/*/CheckpointContractDependencyTests/*` | Impact script host dependency | 0 failed | 1 | 3 | false | n/a |
| CP-cut-ClaudeDialogInputGuardTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/ClaudeDialogInputGuardTests/*` | Commits since de5b80e9 | 0 failed | 7 | 3 | false | n/a |
| CP-cut-LinuxProcFileTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/LinuxProcFileTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-RcFailureHistoryTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/RcFailureHistoryTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-RcProjectSelectionTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/RcProjectSelectionTests/*` | Commits since de5b80e9 | 0 failed | 8 | 3 | false | n/a |
| CP-cut-ReleaseImpactRelationTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/ReleaseImpactRelationTests/*` | Commits since de5b80e9 | 0 failed | 7 | 3 | false | n/a |
| CP-cut-SlackResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut28-antiphon-messaging-tests/ | other | `/*/*/SlackResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 14 | 3 | false | n/a |
| CP-cut-TelegramResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut28-antiphon-messaging-tests/ | other | `/*/*/TelegramResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 8 | 3 | false | n/a |
| CP-cut-C395DirectSlotLaunchGateTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28-antiphon-sessionrunner-tests/ | other | `/*/*/C395DirectSlotLaunchGateTests/*` | Session runner class the range adds | 0 failed | 3 | 3 | false | n/a |
| CP-cut-QualificationRefusalLinesTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/QualificationRefusalLinesTests/*` | Release tool class the range adds | 0 failed | 10 | 3 | false | n/a |
| CP-cut-WindowsSuiteFilterTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut28-antiphon-tests-scripts/ | other | `/*/*/WindowsSuiteFilterTests/*` | Release tool class the range adds | 0 failed | 3 | 3 | false | n/a |
