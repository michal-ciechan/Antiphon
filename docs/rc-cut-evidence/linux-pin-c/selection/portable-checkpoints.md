# Portable checkpoints for rc/2026-12-28

Run on native server2 Linux at `7501a3243271c5f54ef7e415ed87eef1f628a957`. The plan commit is for handoff only. Keep HEAD pinned and use fresh proof throughout. Outside changes to this worktree or its evidence are unsupported and can invalidate the result.

## Final pin

The executable pin is `7501a3243271c5f54ef7e415ed87eef1f628a957` (`refs/heads/rc-pin28c-ready`), `bcf02d06578261e5b535ea7ab85922ecc902d159` plus five test-repair commits only. Comparison base remains `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. No carry. The merge subset was regenerated for that base through this pin: `ok`, `migrations` true, 47 portable filters and 6 Windows filters. Those filters match the existing 47 selector rows. The 48 table rows are unchanged and none were added. Row TSV `43b3c571c6f62138e1900d1751859aad610313ae68e6fd69f129ae16615e7af1`, manifest rows TSV `62d310f4d9a038e895c3d1b8b8b44984f25e033eb700c9a8c1f76bfa44aa979f`, expected-platform-skips 128 entries `081b7434609fdb1d7111eaf1ceb2d87a7897651c1f130363643a5f5936eda59f`.

## What changed since the former pin of this line

The later plan of the cut of `746d22b4e9ce137f221df0728e0d6b0e5e4abde9` is `feat/card-task-98b0a5f4-plan` at `68ba5c7dd33b57d3543a28650dc6ee332cc23a50` (111 rows, 2026-12-26 15:19Z). It is later than `feat/card-task-79046c0d-plan` at `6b6cf15dcf2f77b81d44ac6e71b83680ac5ea974` and carries the same selector digests. `bcf998c0fdc984ffe2c81964a64a81de76d466a1` (109 rows), the commit named by the morning plan, is a different history and is not an ancestor of that tip.

This document starts from the morning plan of this line, `feat/card-task-d78b520b-plan` at `db27e239ffd9e9f3ab0bea4f8666022e20041666` (119 rows: main 33, other 86, selector 46). That plan was for pin `0a8cb3d3633ca42e44b56d81f755204215a7cae8`, which is not an ancestor of `bcf02d06578261e5b535ea7ab85922ecc902d159`. That pin is master `65bdf5ec24112d3d9f7af4a47dd0cd868603c218` merged with `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. Its tree is master's tree. Comparison base is `746d22b4e9ce137f221df0728e0d6b0e5e4abde9` (815 commits). No carry. The merge subset was regenerated for `746d22b4e9ce137f221df0728e0d6b0e5e4abde9..bcf02d06578261e5b535ea7ab85922ecc902d159`. No previous digest was copied.

The selector now emits 47 portable rows and 6 Windows rows. `migrations` is true. The 46 filters from the morning plan are unchanged. The one added selector row is `CP-invariants-antiphon.tests.scripts` (`/*/*.Invariants/*/*` on `tests/Antiphon.Tests.Scripts`), minimum 1, estimate 3, the same shape as the other small invariant rows. Expected-platform-skips grew from 119 entries to 128. Windows still owns the same 6 rows: `CP-merge-windows-e2e`, `CP-merge-windows-antiphon.operatorcli.tests`, `CP-merge-windows-antiphon.serverstack.tests`, `CP-merge-windows-tests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts-AnchoredPathDeleteWitnessTests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts`.

Rows before this cut: 119. Rows after: 48 (main 8, other 40, 28 projects). Checkpoint outputs are `bin-cut28b-*`.

Rule for a row kept beyond the regenerated selection: only the persistence test of a migration this range adds when the selection does not hold that class. Invariant rows and the four `CP-cut-companion-*` rows are already inside the 47. The one row beyond the selection is `CP-cut-RequestedModelAliasAgentIndexTests`, the partial index of `AddAgentTaskAliasHistoryIndex`. `DatabaseReleaseMigrationTests` stays inside `CP-merge-subset-antiphon.migrations.tests`. `AddTranscriptQueueDuplicateChecks` has no persistence class.

Every other whole-class `CP-cut-*` row from the morning plan is dropped. Admission does not require it. The Impact run and the separate Linux run (Linux-only classes and the Integration lane) cover those classes. 72 rows dropped:

- `CP-cut-AgentTaskServiceIntegrationTests`
- `CP-cut-DelegationDispatchRecoveryBoundaryTests`
- `CP-cut-ReleaseTagAllocatorTests`
- `CP-cut-SessionStateWarmupTests`
- `CP-cut-AgentSessionCancelledTurnTests`
- `CP-cut-PostLandEarlyWarningTests`
- `CP-cut-C0824WorkspaceSlotServerTests`
- `CP-cut-ReleasePublishTests`
- `CP-cut-AntiphonCliLauncherTests`
- `CP-cut-C2531HeldSyncDebtTests`
- `CP-cut-C2607ImpactReleaseTests`
- `CP-cut-LandGeneratedArtifactTests`
- `CP-cut-LandingProtocolHarnessTests`
- `CP-cut-LandNonCodeSkipTests`
- `CP-cut-TranscriptPromptSpanTests`
- `CP-cut-BuildOutputNestingTests`
- `CP-cut-ExpectedPlatformSkipRosterTests`
- `CP-cut-QualificationHistoryTests`
- `CP-cut-RcFailedFirstPlannerTests`
- `CP-cut-RcImpactSelectedClassTests`
- `CP-cut-ReleaseCutTests`
- `CP-cut-SessionReconciliationExitEvidenceTests`
- `CP-cut-SessionReconciliationPolicyTests`
- `CP-cut-SessionStatePinQueryTests`
- `CP-cut-SourceRevisionStampContractTests`
- `CP-cut-SessionMessageQueueDeliveryVerificationTests`
- `CP-cut-AbsentLaunchPolicyTests`
- `CP-cut-AppHostRestartTests`
- `CP-cut-C0824WorkspaceSlotCustodyTests`
- `CP-cut-C0824WorkspaceSlotResetTests`
- `CP-cut-CodexSubscriptionUsageProbeTests`
- `CP-cut-QualificationRestartTests`
- `CP-cut-C1818GcOwnerRobustnessTests`
- `CP-cut-ExpectationDirectDeliveryTests`
- `CP-cut-AgentPinPublicationTests`
- `CP-cut-AgentTaskLandDispatchYieldTests`
- `CP-cut-C0824WorkspaceSlotRehomeTests`
- `CP-cut-C2541QuarantineAutoReleaseTests`
- `CP-cut-C2682WarmRetentionTests`
- `CP-cut-DelegateWatchScriptTests`
- `CP-cut-DeliveryFailurePageTests`
- `CP-cut-ExitedSessionRetentionTests`
- `CP-cut-ExitedTranscriptReleaseTests`
- `CP-cut-SettingOverridesApiTests`
- `CP-cut-RunSchedulerTests`
- `CP-cut-BootStallAttentionTests`
- `CP-cut-AntiphonAppFixtureHostPathTests`
- `CP-cut-C2627AbandonedSlotScanTests`
- `CP-cut-C2742RefundedTypingTests`
- `CP-cut-C2742SwallowedEnterTests`
- `CP-cut-C2742UnconfirmedTypingAlarmTests`
- `CP-cut-CandidateProbeRetentionTests`
- `CP-cut-CheckpointContractDependencyTests`
- `CP-cut-ClaudeDialogInputGuardTests`
- `CP-cut-LinuxProcFileTests`
- `CP-cut-RcFailureHistoryTests`
- `CP-cut-RcProjectSelectionTests`
- `CP-cut-ReleaseImpactRelationTests`
- `CP-cut-SlackResilienceTests`
- `CP-cut-TelegramResilienceTests`
- `CP-cut-CheckpointSlotContractTests`
- `CP-cut-CheckpointReadStallWitnessTests`
- `CP-cut-PlanCoverageCommandTests`
- `CP-cut-CheckpointAdmissionBudgetTests`
- `CP-cut-TimeoutTests`
- `CP-cut-TimingJournalTests`
- `CP-cut-CheckpointAdmissionContractTests`
- `CP-cut-CheckpointExecutorLogTests`
- `CP-cut-CheckpointReceiptStallBudgetTests`
- `CP-cut-C395DirectSlotLaunchGateTests`
- `CP-cut-QualificationRefusalLinesTests`
- `CP-cut-WindowsSuiteFilterTests`

Classes the selection still holds, so they need no extra row: `AppHostRestartTests` in `CP-merge-subset-antiphon.tests.scripts`, `C0824WorkspaceSlotCustodyTests` in `CP-merge-subset-sessionrunner`, `TestTimingOperationLabelTests` in `CP-merge-subset-tests`, and `GitInProcessAssemblyTests` in `CP-invariants-antiphon.gitinprocess.tests` (the class lives in that project's invariant namespace). The selector method row `CP-merge-subset-DelegationDispatchRecoveryBoundaryTests` covers only `C1149_C1150_Statement_budgets`.

Not added from the 85 commits reachable here and not from `0a8cb3d3`: `LinuxTestsRunTests` (release-tool Unit; admission does not require a cut row), `LinuxBuildSlotPhaseTests` and `CheckpointOpenFlagTests` (both `[NativeLinuxOnly]`).

## When to stop

- On an ordinary test failure, including a failing RepositoryInvariant test or a missing required UID, record it and let the current group finish, then run the other group too, so one attempt shows every failure. The cut is still RED if anything failed. Say so in the first line and certify nothing beyond what the tool certifies.
- Stop immediately only on a build failure, a refusal, a source mismatch, a missing host, an unleased operation, an invalid required proof or a hard-linked esbuild refusal. If an owned checkpoint is active, use `scripts/antiphon checkpoints stop "$run"` and await its terminal result.
- After both groups have ended, make exactly one recovery run for all outstanding rows of the failed projects. One red row voids the receipts of its whole project report ([rc cut receipts](../orchestration-loop.md#rc-cut-receipts), steps 2 and 3). Do not split that into several small recoveries. A second red is red. Never raise a timeout. List each failing test with its message and the load at the time. Exclude only a row that already has independent valid evidence at this pin. Do not rerun a project whose report validated.
- No source repair, cache or staging workaround, rc ref update, qualification launch, tag, publication or promotion. Push only the plan branch and, on failure, the evidence branch.

## Reproduce the selection

The [cut groups](../orchestration-loop.md#rc-cut-receipts) use all 47 portable rows from the merge subset. Windows owns the other 6. The four companion rows are inside those 47 (CARD-2691). They run on the main group's warm build and earn no Impact admission credit.

Use Bash at the worktree root. Set `plan_sha` to the docs commit on `feat/card-task-72a98270-plan` (the parent of the empty tip commit whose message names that SHA). Its tree is the pin's tree plus this file. Read that commit through Git without checking it out. Use Node for data scripts. Direct builds use native `bin/` and `obj/`. Checkpoint rows use the `bin-cut28b-*` outputs in the table.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=7501a3243271c5f54ef7e415ed87eef1f628a957
base=746d22b4e9ce137f221df0728e0d6b0e5e4abde9
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END {exit bad}'
git fetch origin refs/heads/feat/card-task-72a98270-plan
git merge-base --is-ancestor "$plan_sha" FETCH_HEAD
test "$(git diff --name-only "$pin" "$plan_sha")" = docs/rc-cut-plan/portable-checkpoints.md
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut28b-linux-XXXXXXXX")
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
assert.equal(entries.length, 128)
assert.equal(sha(roster), '081b7434609fdb1d7111eaf1ceb2d87a7897651c1f130363643a5f5936eda59f')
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
assert.equal(selected.length, 47)
assert.equal(new Set(rows.map(r => r.id)).size, 48)
assert.equal(new Set(rows.map(r => r.project)).size, 28)
assert.equal(tsv(selected), tsv(selection.filters))
assert.equal(sha(tsv(selected)), '43b3c571c6f62138e1900d1751859aad610313ae68e6fd69f129ae16615e7af1')
assert.equal(sha(tsv(rows)), '62d310f4d9a038e895c3d1b8b8b44984f25e033eb700c9a8c1f76bfa44aa979f')
fs.writeFileSync(dir+'rows.tsv', tsv(selected))
fs.writeFileSync(dir+'manifest-rows.tsv', tsv(rows))
for (const [group,count] of [['main',8],['other',40]]) {
  const batch = rows.filter(r => r.group === group)
  assert.equal(batch.length, count)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  fs.writeFileSync(dir+group+'.ids', batch.map(r => r.id).join(',')+'\n')
}
console.log('Verified portable rows, execution order, two groups and expected skips')
ENDNODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut28b-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" > "$ev/import.log" 2>&1 < /dev/null
cat "$ev/import.log"
sha256sum "$manifest" | tee "$ev/manifest-sha256.txt"
```

Compare the imported IDs, project mappings, filters, minimums, estimates and nonserial settings with the table. The migration rule sets the main subset estimate to 60 minutes and produces a 180-minute timeout advisory. Covers numbers are the selector order. TSVs contain ID, project and unescaped filter separated by tabs, UTF-8 without BOM with LF after each row.

## Prepare each group

Run the 8 main rows first. Start the other 40 as soon as the main run has ended, with no pause between the groups, whether it was green or had ordinary test failures. Capture source-verified discovery for `tests/Antiphon.Tests` before the main run, because that group holds `CP-invariants-tests`. Capture the second group's discovery, the Contracts host and Chromium after the main run has released the build and before the other run. One build at a time. Do not put the full second-group discovery ahead of the first row. Keep the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723) in this worktree with warm native `bin/` and `obj/` for direct builds, a single build at a time, separate slot leases for direct drivers and isolated test runners. Checkpoint rows use their table output and take their own slot. Capture wall times, slot grants and build logs. Keep all evidence inside the assigned worktree. Place scratch evidence under `$ev` and original runs in `.antiphon/checkpoints/`.

Before the second group, prepare E2E. If Chromium is missing on the host, install it with the `playwright.ps1 install chromium` of the built E2E output, and report it. If dependencies are absent use `scripts/antiphon build-slot --label cut28b-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut28b-client-build -- npm --prefix client run build`.

Capture source-verified compiled TUnit discovery for each project with an invariant in the group about to run, and for Contracts before the second group. Retain the complete case lists of the classes named under Required passing results. A class with constructor arguments shows them in its type name. Set `project` to the corresponding table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut28b-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut28b-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

The nonempty Contracts host must come from the build before the Contracts rows run. Preserve its path, hash and build log. Never stage it manually.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to read complete multiline records. Retain assembly and diagnostic hashes. For each namespace row, match `/*/*.Invariants/*/*` in its project, confirm the namespace ends in `.Invariants` and require the same membership as the `RepositoryInvariant` category. Reject duplicates, mismatches and empty selections. Set `inventory` to the group's JSON file with `sourceSha` and a `rows` array of `id`, `project`, `filter` and expanded `uids`. A new row whose discovered count is below its floor gets that floor corrected before the group runs. Do not run a row whose floor cannot be met.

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

Require strict clean source, verified builds with analyzers, exact filters and floors, and every required UID in fresh TRX. Explain any admitted placement skip by identity, count and exact reason from the pin's `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs`. Keep that check separate from the 128-entry expected-platform-skips digest.

### Required passing results

These names apply only where the selection holds the class or the named case. The dropped whole-class rows are not required here.

- In `CP-merge-subset-tests` name `TestTimingOperationLabelTests.C1620_EveryVocabularyLabelIsKept` and `C1620_UnlistedOperationTextStaysOmitted` as passing. The selection holds that class whole. This pin does not contain `C1620_EveryCallSiteOperationLabelIsKept`.
- In `CP-merge-subset-DelegationDispatchRecoveryBoundaryTests` require the selected case `C1149_C1150_Statement_budgets` to pass. The selection does not hold the rest of the class.
- In `CP-invariants-antiphon.tests.invariants` name `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` as passing.
- In `CP-merge-subset-antiphon.resilience.tests` report the full `ResilienceOptionsAndTelemetryTests` class with discovery and passing counts, zero skipped or missing, naming `Retry_terminal_and_circuit_signals_are_exported_once` separately.
- In `CP-merge-subset-antiphon.tests.scripts` report the full `AppHostRestartTests` class with discovery and passing counts, zero missing, naming `An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once` separately.
- In `CP-invariants-antiphon.gitinprocess.tests` require the namespace proof and the full `GitInProcessAssemblyTests` class (three cases), naming `Mirror_holds_the_gitinprocess_tests` separately. The class is in that project's invariant namespace. The merge-subset row does not name it.
- In `CP-merge-subset-sessionrunner` report the full `C0824WorkspaceSlotCustodyTests` class with discovery and passing counts, zero skipped or missing.
- In the four `CP-cut-companion-*` rows require one executed and passed case each, zero skipped: `C2368_CheckpointOutputReleasesAndReusesSlot`, `C2368_ReferenceFolderIsATrackedLinuxDefault`, `C2368_TrackedReferenceFolderReachesSdk` and `C495_VersionAdvertisesLandV2`. They grant no Impact admission credit.
- In `CP-invariants-tests` require all six `PlanCheckpointClassSelectionGuardTests` cases, specifically `C2082_Repository_readers_belong_to_the_invariant_namespace`. Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with its limit of 15,000. Report the count if emitted. Require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` and both `TestLaneCategoryGuardTests` cases `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- For Contracts require all three `CheckpointBoundedReaderTests` cases including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`, plus `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read`. The selection does not hold `CheckpointContractDependencyTests`. The Contracts host must be the nonempty file the discovery build produced.
- In `CP-cut-RequestedModelAliasAgentIndexTests` require the one case `Alias_history_check_uses_the_partial_agent_index` to pass.
- Name `C1385_RegistryMatchesNarrowGraph` with its elapsed time against its 45 s and 77 s limits. Name `CP-merge-subset-antiphon.migrations.tests` and `CheckpointTempLifecycleTests.setup_failure_runs_teardown`.

### Evidence and reporting

Report all 48 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give group startup and wall times, builds and slot waits. Flag any group over 30 minutes. Record the one-minute load average every minute while rows run. Report minimum, maximum and median per group.

On failure, separate failed, interrupted, unexecuted and unproven green rows. A failed report certifies no rows. For a failed multi-project group use the original independent project reports for any valid proof, with the same checks. The one recovery run for every outstanding row of the failed projects is the only rerun.

Preserve each failure in the final report itself before releasing the workspace. Copy the failing row's console, TRX and reports into the full task report, or push them to `feat/card-task-72a98270-evidence` and give its name and full SHA. Include verbatim failure output, the failing TRX records with stacks and counters, and the associated group and project report entries. Include run IDs, exact paths, SHA-256 checksums and unedited CHECKPOINT and CHECKPOINT-TIMING lines. State which artifacts were never emitted. Omit secrets and identify any necessary redactions. Keep generated files out of the task branch. Leave raw `.diag` logs over 25 MiB out of the archive. The evidence guard refuses some file names, so use `.txt` or `.xml.txt` names in the archive copy.

Preserve selector output, manifests, original reports, console logs, TRX, discovery inventories, checksums and timing lines. Keep raw diagnostics and TSVs under `$ev`. Include TSV text as `.txt` in the transfer directory under the [evidence pack rules](../testing-and-build.md#evidence-pack-content-card-2126). Index and guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Return archive path, size, SHA-256 and index path. Copy those three into the report's first lines.

When the archive is ready and guarded, end the turn blocked with one line: `archive ready: <absolute path> <bytes> <SHA-256>; asks: confirm it is copied`. Wait for the orchestrator before the full final report. Do not clean, move or rebuild in between.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskMidTurnRefineTests*)\|(C0824WorkspaceSlotRoleGateTests*)\|(Card1277PtyHostFixtureTests*)\|(Card1761RunnerReadPollTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationTestServicesTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LandGraphEvaluationTests*)\|(LandRefusalDeliveryWitnessTests*)\|(LandingGitBatchingTests*)\|(LiveLaneEvidenceTests*)\|(LiveLaneExecutableTests*)\|(LiveLaneFingerprintTests*)\|(LiveLaneInventoryTests*)\|(LiveLaneIsolationTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(RepositoryMutationLeaseTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestDbFixtureLifecycleTests*)\|(TestSelectionTests*)\|(TestTimingOperationLabelTests*)/*` | 37 merge subset | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*.Invariants/*/*` | 15 merge subset | 0 failed | 1 | 12 | false | n/a |
| CP-merge-subset-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | 42 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 43 merge subset | 0 failed | 2 | 3 | false | n/a |
| CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 44 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 45 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 46 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C495_VersionAdvertisesLandV2 | cut | tests/Antiphon.Tests -> bin-cut28b-antiphon-tests/ | main | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 47 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.server.attention.tests | cut | tests/Antiphon.Server.Attention.Tests -> bin-cut28b-antiphon-server-attention-tests/ | other | `/*/*/(AttentionServiceTests*)/*` | 23 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut28b-antiphon-tests-checkpoints-contracts/ | other | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 39 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-merge-subset-RemoteScriptContractTests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28b-antiphon-serverstack-tests/ | other | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | 41 merge subset | 0 failed | 1 | 30 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut28b-antiphon-e2e/ | other | `/*/*/(ContractSnapshotTests*)\|(LandDeliveryFixtureProbeTests*)/*` | 17 merge subset | 0 failed | 5 | 20 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28b-antiphon-sessionrunner-tests/ | other | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 36 merge subset | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut28b-antiphon-tests-scripts/ | other | `/*/*/(AppHostRestartTests*)\|(LiveLaneParityTests*)\|(LiveLaneProjectIsolationTests*)\|(LiveLaneStatusTests*)/*` | 40 merge subset | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut28b-antiphon-migrations-tests/ | other | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(DatabaseReleaseMigrationTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(WholeMigrationHistoryTests*)/*` | 20 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut28b-antiphon-server-persistence-tests/ | other | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 31 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut28b-antiphon-tests-invariants/ | other | `/*/*.Invariants/*/*` | 12 merge subset | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut28b-antiphon-server-hosting-tests/ | other | `/*/*/(SessionQueueAbandonTests*)/*` | 27 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut28b-antiphon-server-phonehome-tests/ | other | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 32 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut28b-antiphon-server-sessionqueue-tests/ | other | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 34 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut28b-antiphon-agents-pty-tests/ | other | `/*/*/(LiveClaudeDeliveryWiringTests*)\|(LiveClaudeEvidenceWiringTests*)\|(LiveClaudeExecutableWiringTests*)\|(LiveClaudeIsolationWiringTests*)\|(LiveClaudeStartupWiringTests*)\|(ProcessSpawnLimitTests*)/*` | 16 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut28b-antiphon-gitinprocess-tests/ | other | `/*/*/(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | 18 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut28b-antiphon-messaging-tests/ | other | `/*/*/(InboxConversationMigrationTests*)/*` | 19 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut28b-antiphon-resilience-tests/ | other | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 21 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut28b-antiphon-server-agenttui-tests/ | other | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 22 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.expectations.tests | cut | tests/Antiphon.Server.Expectations.Tests -> bin-cut28b-antiphon-server-expectations-tests/ | other | `/*/*/(ExpectationDebtTests*)/*` | 24 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut28b-antiphon-server-git-tests/ | other | `/*/*/(GitIndexLockTests*)/*` | 25 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.hostload.tests | cut | tests/Antiphon.Server.HostLoad.Tests -> bin-cut28b-antiphon-server-hostload-tests/ | other | `/*/*/(C1514TaskLoadWindowTests*)/*` | 26 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-1 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28b-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 28 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-2 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28b-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 29 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-3 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut28b-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandReceiptTests*)/*` | 30 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut28b-antiphon-server-receiptscan-tests/ | other | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 33 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.serverstack.tests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28b-antiphon-serverstack-tests/ | other | `/*/*/(LinuxSharedCompilerPolicyTests*)/*` | 35 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut28b-antiphon-tests-checkpoints/ | other | `/*/*/(C1307CliCancellationTests*)\|(CheckpointReceiptSafetyTests*)/*` | 38 merge subset | 0 failed | 10 | 5 | false | n/a |
| CP-cut-RequestedModelAliasAgentIndexTests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut28b-antiphon-server-persistence-tests/ | other | `/*/*/RequestedModelAliasAgentIndexTests/*` | Persistence of AddAgentTaskAliasHistoryIndex; selection lacks it | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut28b-antiphon-agents-pty-tests/ | other | `/*/*.Invariants/*/*` | 1 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut28b-antiphon-e2e/ | other | `/*/*.Invariants/*/*` | 2 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut28b-antiphon-gitinprocess-tests/ | other | `/*/*.Invariants/*/*` | 3 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut28b-antiphon-markdownpdf-tests/ | other | `/*/*.Invariants/*/*` | 4 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut28b-antiphon-messaging-tests/ | other | `/*/*.Invariants/*/*` | 5 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut28b-antiphon-ptyhost-tests/ | other | `/*/*.Invariants/*/*` | 6 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut28b-antiphon-resilience-tests/ | other | `/*/*.Invariants/*/*` | 7 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut28b-antiphon-server-git-tests/ | other | `/*/*.Invariants/*/*` | 8 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.serverstack.tests | cut | tests/Antiphon.ServerStack.Tests -> bin-cut28b-antiphon-serverstack-tests/ | other | `/*/*.Invariants/*/*` | 9 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut28b-antiphon-sessionrunner-tests/ | other | `/*/*.Invariants/*/*` | 10 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.assemblycensus | cut | tests/Antiphon.Tests.AssemblyCensus -> bin-cut28b-antiphon-tests-assemblycensus/ | other | `/*/*.Invariants/*/*` | 11 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut28b-antiphon-tests-scripts/ | other | `/*/*.Invariants/*/*` | 13 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.tui | cut | tests/Antiphon.Tests.Tui -> bin-cut28b-antiphon-tests-tui/ | other | `/*/*.Invariants/*/*` | 14 merge subset | 0 failed | 1 | 3 | false | n/a |
