# Linux checkpoints for rc/2026-12-23, attempt 8

Run 33 portable rows on native server2 Linux. Keep the assigned worktree at `b2ced281f77844c0d633d85d8dc339a5af66c4d8` throughout. The comparison base is `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`. Start with empty evidence and no credit from any prior pin.

**Stop at the first failure or refusal.** Save the exact error, affected test and available evidence. This includes unleased work, missing hosts, invalid receipts, missing UIDs and a hard-linked esbuild refusal. Leave caches and source intact. No recovery, manual staging, push, rc ref change, qualification, tag, publication or promotion. Outside writers are unsupported and can invalidate the result.

## Selection

The fresh merge subset has 35 rows. Three run on Windows, leaving 11 namespace invariants and 21 ordinary rows here. The separate uncapped Impact selection includes `CheckpointContractDependencyTests`. The merge subset omits that class, so the plan runs it once in a separate row on the same Contracts build to check the [script host declarations](../investigations/2026-12-23-why-missed-checkpoint-contracts-script-host.md). Its result is additional to selector coverage. The migration selector applies.

Use [the two cut groups](../orchestration-loop.md#rc-cut-receipts) and the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723). Finish and validate all six main rows before starting the other 27. Group entries run longest estimate first. The table's Covers numbers record the original portable selector order. Both TSV files use ID, project and unescaped filter separated by tabs, UTF-8 without BOM and one LF per row, including the last.

## Prepare

Use Bash from the worktree root. Set `plan_sha` to the caller's full plan commit. Use Node for data scripts. Keep the plan outside tracked paths and never check out its commit.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=b2ced281f77844c0d633d85d8dc339a5af66c4d8
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
git fetch origin refs/heads/feat/card-task-b0a6afe3
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut8-linux-XXXXXXXX")
export ev pin
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
scripts/antiphon impacted-classes --merge-subset --range "$base..$pin" --json > "$ev/merge-subset.json"
node <<'NODE'
const fs = require('node:fs')
const assert = require('node:assert/strict')
const hash = text => require('node:crypto').createHash('sha256').update(text).digest('hex')
const root = process.env.ev + '/'
const selection = JSON.parse(fs.readFileSync(root + 'merge-subset.json'))
const {entries} = JSON.parse(fs.readFileSync('tests/expected-platform-skips.json'))
const canonical = entries.map(e => [e.platform, e.test, e.reasonClass?.trim() || 'platform', e.reasonPrefix].join('\n')).sort().join('\n')
assert.equal(entries.length, 68)
assert.equal(hash(canonical), 'b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de')
const rows = fs.readFileSync(root + 'portable-checkpoints.md','utf8').split(/\r?\n/)
  .filter(s => s.startsWith('| CP-')).map(s => {
    const [id,,build,,quoted,covers,,min,minutes,serial] = s.slice(2).split(' | ')
    assert.equal(serial,'false')
    return {id, project:build.split(' -> ')[0], treenodeFilter:quoted.slice(1,-1).replaceAll('\\|','|'),
            num:parseInt(covers,10), min:Number(min), minutes:Number(minutes)}
  })
const tsv = list => list.map(r => [r.id,r.project,r.treenodeFilter].join('\t')+'\n').join('')
const selected = rows.filter(r => Number.isInteger(r.num)).sort((a,b) => a.num-b.num)
assert.equal(selected.length,32)
assert.equal(new Set(rows.map(r => r.id)).size,33)
assert.equal(new Set(rows.map(r => r.project)).size,21)
assert.equal(tsv(selected),tsv(selection.filters))
assert.equal(hash(tsv(selected)), 'c998894e5306cdaddd33eddcd3e457b22c0aeb6248ef53056e212eeac4e2a0ce')
assert.equal(hash(tsv(rows)), '915b099464dfe5d50d03c328876b507b3c8633d0f32992ca31d8f4a5e8be3e81')
fs.writeFileSync(root+'rows.tsv', tsv(selected))
fs.writeFileSync(root+'manifest-rows.tsv', tsv(rows))
for (const [name,n] of [['main',6],['other',27]]) {
  const group = rows.filter(r => (r.project==='tests/Antiphon.Tests') === (name==='main'))
  assert.equal(group.length,n)
  assert(group.every((r,i) => !i || group[i-1].minutes >= r.minutes))
  fs.writeFileSync(root+name+'.ids',group.map(r => r.id).join(',')+'\n')
}
console.log('Verified selection, skip roster and both groups')
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut8-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" 2>&1 | tee "$ev/import.log"
```

Compare the imported build mappings, row IDs, filters, minimums, estimates and nonserial settings to the table. The 60-minute migration estimate produces a timeout advisory. Retain the manifest hash. All output stays under this worktree, with checkpoint reports in `.antiphon/checkpoints/` and other evidence under `$ev`.

## Before each group

Use the same warm worktree and standard `bin/` and `obj/` throughout. Use one build at a time and a separate slot per direct build or test. Capture timing and slot lines. For the second group, prepare E2E first. If dependencies are absent run `scripts/antiphon build-slot --label cut8-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut8-client-build -- npm --prefix client run build`. Use isolated test runners.

Prepare source-verified compiled discovery once for each project with an invariant in the group. Also prepare Contracts in the second group. Set `project` to the table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut8-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut8-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

**The Contracts host must be present and nonempty after that build and before its rows run.** Keep the path, checksum and build log. It must come from project staging.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` for complete multiline records. Retain diagnostic and assembly hashes. Match the exact namespace filter `/*/*.Invariants/*/*` in the owning project. Check that the namespace ends in `.Invariants` and its discovered membership agrees with the `RepositoryInvariant` category. Bind all expanded UIDs, including argument variants. Reject mismatches, duplicates and empty selections. Set `inventory` to a per-group JSON file containing `sourceSha` and a `rows` array of `id`, `project`, `filter` and `uids`. Keep ordinary Contracts cases separate.

## Run and validate each group

Set `group=main` first and `group=other` only after the main group validates. Use the default Linux concurrency of two rows, with one shared build per project in each run. The scheduler acquires its own leases and can carry the build lease into its first row. Do not add a slot wrapper, `--serial` or `--total-timeout`.

```bash
ids=$(cat "$ev/$group.ids")
test -n "$ids"
log="$ev/$group.log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --expected-source-sha "$pin" \
  --strict-source --analyzers --max-wait 60s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
printf 'run=%s exit=%s\n' "$run" "$rc"
```

Exit 75 means active. Inspect the journal and row consoles. On a confirmed failure stop the active owned run with `scripts/antiphon checkpoints stop "$run"` and await its terminal result. While exit 75 persists, wait on the same ID. A terminal nonzero exit stops the cut.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee -a "$log" || rc=$?
printf 'run=%s exit=%s\n' "$run" "$rc"
```

On success, set `report` to the original `.antiphon/checkpoints/<run>/report.json`. Copy the reports and `rows/<id>/run.trx` files with the original layout into a fresh `pack` per group. Preserve the original paths in the receipts. While original files are available validate each exact `id` twice.

```bash
args=(--expected-source-sha "$pin" --rows "$id")
if [[ "$id" == CP-invariants-* ]]; then
  args+=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" "${args[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack "${args[@]}"
```

Require strict clean source, verified builds with analyzers, exact filters, floors and complete UIDs. Account for each skip by identity, count and exact reason against the pinned checkpoint `WindowsUnitSkipRoster.cs`. The 68-entry nightly roster is a separate input. A failed report gives no credit. Keep independent project reports and list failed, interrupted, unexecuted and unproven rows separately.

### Required passing TRX cases

- In `CP-invariants-tests`, require all six `PlanCheckpointClassSelectionGuardTests` cases, including `C2082_Repository_readers_belong_to_the_invariant_namespace`. The pin stages the complete ReceiptScan census tree.
- Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` in that row. The count must be below 15,000. Report the test's count if emitted and label any independent count separately.
- In the same row require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` and both `TestLaneCategoryGuardTests` methods `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- In the selected Contracts row require `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` and all three `CheckpointBoundedReaderTests` cases, including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`. In the extra row require `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`.

### Handoff

Record all 33 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and wall seconds. Give group startup and wall times, build and slot waits. Flag any group over 30 minutes. The previous two-group Linux cut measured 10.920 s startup and 1,013.562 s wall for main, 17.544 s and 1,076.958 s for other. Coverage changed.

Preserve original CHECKPOINT and CHECKPOINT-TIMING lines, reports, TRX, discovery, selection, manifest and checksums. Keep raw diagnostics and TSVs under the evidence root. Include text copies of the TSVs as `.txt` in the transfer directory, using only [admitted evidence types](../testing-and-build.md#evidence-pack-content-card-2126). Guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Report archive path, size, SHA-256 and index path. Leave evidence out of Git.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(C1514TaskLoadWindowTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 26 selector | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 11 namespace | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 28 selector | 0 failed | 104 | 10 | false | n/a |
| CP-merge-subset-tests-land-3 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | 29 selector | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 27 selector | 0 failed | 32 | 5 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | merge-high-radius | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 32 selector | 0 failed | 2 | 3 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | merge-high-radius | `/*/*/(ContractSnapshotTests*)/*` | 13 selector | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut-antiphon-migrations-tests/ | merge-high-radius | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 15 selector | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut-antiphon-server-persistence-tests/ | merge-high-radius | `/*/*/(AppDbContextModelTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 20 selector | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-antiphon-tests-checkpoints-contracts/ | merge-high-radius | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 31 selector | 0 failed | 1 | 10 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut-antiphon-tests-invariants/ | merge-high-radius | `/*/*.Invariants/*/*` | 10 namespace | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut-antiphon-server-hosting-tests/ | merge-high-radius | `/*/*/(SessionQueueAbandonTests*)/*` | 19 selector | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut-antiphon-server-phonehome-tests/ | merge-high-radius | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 21 selector | 0 failed | 1 | 7 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut-antiphon-server-sessionqueue-tests/ | merge-high-radius | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 23 selector | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*/(ProcessSpawnLimitTests*)/*` | 12 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | merge-high-radius | `/*/*/(InboxConversationMigrationTests*)/*` | 14 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | merge-high-radius | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 16 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut-antiphon-server-agenttui-tests/ | merge-high-radius | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 17 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut-antiphon-server-git-tests/ | merge-high-radius | `/*/*/(GitIndexLockTests*)/*` | 18 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut-antiphon-server-receiptscan-tests/ | merge-high-radius | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 22 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | cut | tests/Antiphon.Server.TaskProgress.Tests -> bin-cut-antiphon-server-taskprogress-tests/ | merge-high-radius | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | 24 selector | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 25 selector | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 1 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | merge-high-radius | `/*/*.Invariants/*/*` | 2 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut-antiphon-gitinprocess-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 3 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut-antiphon-markdownpdf-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 4 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 5 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut-antiphon-ptyhost-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 6 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 7 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut-antiphon-server-git-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 8 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*.Invariants/*/*` | 9 namespace | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut-antiphon-tests-checkpoints/ | merge-high-radius | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 30 selector | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-antiphon-tests-checkpoints-contracts/ | merge-high-radius | `/*/*/CheckpointContractDependencyTests/*` | Impact host staging | 0 failed | 1 | 2 | false | n/a |
