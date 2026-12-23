# Portable cut checkpoints for rc/2026-12-23, attempt 5

Run **31 rows in 21 project groups** on native server2 Linux at `1fc5958df930d0a0cea4e29ddebcde43ff257ea1`. Keep HEAD at that commit. Use the transfer branch only to read this file. Keep the worktree private throughout. Concurrent outside writes are unsupported.

**Stop on the first failure or refusal.** Preserve the exact message, run ID and partial evidence. Do not retry, recover, change caches, repair source or push anything on failure. This includes any C1385, derived-index, C2607 or C487 failure. Leave the rc ref, qualification, tags, publication and promotion to the caller and operator.

## What the pin selects

The comparison range is `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff..1fc5958df930d0a0cea4e29ddebcde43ff257ea1`. Start with zero carry from Impact run `23091e6c` and all previous cut attempts.

- The fresh `impacted-classes --merge-subset --range` result gives 11 repository invariant rows and 20 ordinary portable rows in the order below. The only native row, `CP-merge-windows-antiphon.tests.checkpoints.contracts`, ran on Windows. Migrations are selected.
- The separate `--release-uncapped` result for subsequent Impact qualification is complete across 744 changed paths. It covers 1,753 entries for 1,747 classes, with 936 owed-only entries, 42 portable filters and four Windows filters. This includes 12 classes from the new Settings test project. These filters do not expand the cut table.
- The pinned 68-entry skip roster has canonical digest `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`. The Windows entry for `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` selects that class for Impact. Require this test to pass on Linux in the portable Contracts row.

### Cases that need fresh proof

In `CP-invariants-tests`, record discovery and a passing TRX result for each method below. Each already belongs to the invariant filter. Count it once.

| Method | Why it matters |
|---|---|
| `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph` | Attempt 4 failed on stale graph records after the ReceiptScan glob change. This pin includes the graph refresh and the Settings project split. |
| `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` | The earlier index mismatch and the incomplete run at `daee0b8e4` give no evidence for this pin. |
| `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` | `daee0b8e4` stages only top-level ReceiptScan census files. Record the main test assembly directory's recursive file count. Stale warm files can still violate the strict limit of fewer than 10,000. |

Retain the Hosting row for `SessionQueueAbandonTests` after `AbandonWebAppFactory` isolated periodic recovery. Check the nested-fixture census in `TestLaneCategoryGuardTests` in the main invariant row. The ReceiptScan row covers the split notification and scan tests.

The following changes are in the pin and the separate Impact selection. Keep the exact cut filters below.

- CARD-2673 commit `fe40bc3a568dbbeffd148b433f1c7f51618cba0b` is a verified ancestor. It enables Git long paths for repository commands. Impact includes `RepoCommandExecutorTests`.
- `ReleaseGateFixture` and `FailedFirstArmCases` keep growing suites' chunk timestamps within the ledger window. C2607 restart and C487 parity and self-hop fixtures isolate inherited `ANTIPHON_RC_BUILD_MODE=selected`. Restart summaries include terminal outcome and completion time, and parity accounts for chunk-attempt files. Impact includes `ReleaseGateRunTests`, `RcFailedFirstExecutionTests`, `C2607ImpactReleaseTests` and `NightlyTestsParityTests`.
- CARD-2676 confines runner children to fixture directories and disables persisted overrides. Impact includes `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`. Use only isolated test runners.

## Import the pinned selection

Follow [strict cut receipts](../orchestration-loop.md#rc-cut-receipts), [checkpoint execution](../testing-and-build.md#checkpoint-runner-tool-card-0723) and [release gates](../release-gates.md). Use Bash and Node. Set `plan_sha` to the full transfer commit from the handoff. Keep every manifest, preview, inventory, receipt and archive in this worktree, under the fresh evidence root or the tool's own results directory.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
export pin=1fc5958df930d0a0cea4e29ddebcde43ff257ea1
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
cd "$(git rev-parse --show-toplevel)"
test "$(uname -s)" = Linux
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
test -n "$plan_sha"
git fetch origin refs/heads/feat/card-task-fe643737
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut-linux-XXXXXXXX")
export ev
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
node <<'NODE'
const fs = require('node:fs')
const assert = require('node:assert/strict')
const dir = process.env.ev
const lines = fs.readFileSync(dir + '/portable-checkpoints.md', 'utf8').split(/\r?\n/)
const groups = new Map()
const records = lines.filter(line => line.startsWith('| CP-')).map(line => {
  const [id,, build,, quoted] = line.slice(2).split(' | ')
  const project = build.split(' -> ')[0]
  const filter = quoted.slice(1, -1).replaceAll('\\|', '|')
  if (!groups.has(project)) groups.set(project, [])
  groups.get(project).push(id)
  return [id, project, filter].join('\t') + '\n'
})
const rows = records.join('')
assert.equal(records.length, 31)
assert.equal(groups.size, 21)
assert.equal(require('node:crypto').createHash('sha256').update(rows).digest('hex'),
  '9d1af3ba2e802ef1ede2a207861f228b2e08d14e0acb8a4753cf3aaf1c703a17')
fs.writeFileSync(dir + '/rows.tsv', rows)
fs.writeFileSync(dir + '/groups.tsv',
  Array.from(groups, ([project, ids]) => project + '\t' + ids.join(',') + '\n').join(''))
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

The ordered SHA-256 covers the UTF-8 ID, project and unescaped filter separated by tabs, with LF after every row, no header or BOM. The same cut rows were selected again after the graph refresh. Verify the 31 imported rows, build mappings and minimums against this table and `rows.tsv`. A refusal ends the attempt.

## Run one project at a time

Read each project and its comma-separated IDs from `groups.tsv`. Run the main `tests/Antiphon.Tests` group first to check the previous failures early. Then take the other groups in file order, omitting the completed group. Keep every group's IDs in the listed order. Use native `bin/` and `obj/` and one shared checkpoint build per group. Leave caches and existing outputs alone. A hard-linked npm esbuild refusal needs separate recovery authority.

1. Before E2E, rebuild `client/dist` at the pin. If dependencies are missing, use `scripts/antiphon build-slot --label rc-client-ci -- npm --prefix client ci`. Then use `scripts/antiphon build-slot --label rc-client-build -- npm --prefix client run build`.
2. Before running any group containing an invariant row, capture source-verified compiled TUnit discovery. Create fresh project-specific diagnostic and results directories under `$ev` and set `diag` and `results` to those paths. Use separate leases for the build and listing.

```bash
scripts/antiphon build-slot --label rc-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo
scripts/antiphon build-slot --label rc-discovery-list -- dotnet run --project "$project" --no-build -- --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"
```

3. Retain the assembly and diagnostic hashes. Use the pinned `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` reader in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` so multiline cases survive. Select all nodes with category `RepositoryInvariant`. Save a JSON inventory at `$inventory` containing `sourceSha` and a `rows` array with `id`, `project`, `filter` and distinct expanded `uids`. Require a nonempty match for every invariant filter. Keep raw diagnostics private.
4. Run the imported manifest once for this project's nonempty `$ids`. Checkpoints take their own leases. Capture the run ID even if the command returns 75.

```bash
test -n "$ids"
log="$ev/$(basename "$project").log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --strict-source --analyzers --serial \
  --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
printf 'run=%s exit=%s\n' "$run" "$rc"
```

5. On exit 75 inspect the active console and journal. On a confirmed failure, stop only this owned checkpoint run with `scripts/antiphon checkpoints stop "$run"` if active and await terminal state. Preserve the exact error. While healthy, repeat the wait below on each exit 75. Only terminal exit 0 permits validation. Any other terminal exit stops the attempt.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee -a "$log" || rc=$?
printf 'run=%s exit=%s\n' "$run" "$rc"
```

6. Keep the original logs, reports and TRX under `$PWD/.antiphon/checkpoints/$run`. Copy `report.json`, `report.md` and every `rows/<id>/run.trx` into a separate pack per run. Preserve the original paths in each report. Check the pack with `scripts/antiphon checkpoints guard-evidence --evidence "$pack"`.
7. For each ID, validate both receipts before moving on. Set `report` to the original `report.json` and `id` to the exact row ID. Require strict clean source on the report, build and row, verified build provenance, analyzers on, exact filters, minimums and TRX identities. Report missing or extra UIDs and every skip with ID, platform and reason. Unexpected skips fail the cut.

```bash
extra=()
if [[ "$id" == CP-invariants-* ]]; then
  extra=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" --expected-source-sha "$pin" --rows "$id" "${extra[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack --expected-source-sha "$pin" --rows "$id" "${extra[@]}"
```

## Return evidence

Account for all 31 IDs in an index with project, run ID, report path, executed, passed, failed, skipped, wall seconds, missing UIDs and validation outcomes. Separate failed rows, green rows without valid proof and unstarted rows. A failed report grants no credit to siblings. Preserve the original CHECKPOINT and CHECKPOINT-TIMING lines. Return a private guarded archive with the plan, both TSVs, manifest, inventories, validation logs, checksums, index and receipt packs. Use a `.txt` suffix on transfer copies of TSVs to preserve their bytes under the content guard. Exclude secrets, caches and build output. Report the absolute archive path, size, SHA-256, index path and evidence root. Leave HEAD pinned and tracked files clean.

### Performance budget

Share expensive fixtures once per assembly. Keep per-test timings and record admission wait, discovery, build, startup, test, teardown and wall times by row and project. Mark unavailable measurements unknown. Flag a selection or group over 30 minutes for Debug follow-up with membership, run ID, host load and pin. Attempt 4 already exceeded 30 minutes overall.

Estimates are provisional from `705a2307` and `df9ec43a`. Record this run's actuals for CARD-1404. The [migration rule](../orchestration-loop.md#rc-cut-receipts) sets the main ordinary row estimate to 60 minutes, which triggers an importer advisory for its 180-minute timeout (CARD-1720). Keep finite admission and execution bounds. No timeout extensions or retries.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | cut-1 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 4 | true | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | cut-2 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 5 | true | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut-antiphon-gitinprocess-tests/ | cut-3 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut-antiphon-markdownpdf-tests/ | cut-4 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | cut-5 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut-antiphon-ptyhost-tests/ | cut-6 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | cut-7 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut-antiphon-server-git-tests/ | cut-8 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | cut-9 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut-antiphon-tests-invariants/ | cut-10 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 4 | true | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-11 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 8 | true | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | cut-12 | `/*/*/(ProcessSpawnLimitTests*)/*` | ProcessSpawnLimitTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | cut-13 | `/*/*/(ContractSnapshotTests*)/*` | ContractSnapshotTests | 0 failed | 5 | 5 | true | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | cut-14 | `/*/*/(InboxConversationMigrationTests*)/*` | InboxConversationMigrationTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut-antiphon-migrations-tests/ | cut-15 | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | AddReviewRunExecutorClaimMigrationTests, BaselineEquivalenceTests, LegacyMigrationChainTests, MigrationWindowGuardTests, RestrictCapabilityScopeDeleteMigrationTests, WholeMigrationHistoryTests | 0 failed | 1 | 5 | true | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | cut-16 | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | DatabaseReadResilienceTests, HttpReadResilienceTests, HttpResilienceRegistrationTests, ResilienceBudgetTests, ResilienceCircuitTests, ResilienceOptionsAndTelemetryTests, ResiliencePredicateTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut-antiphon-server-agenttui-tests/ | cut-17 | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | AgentTuiSecretMigrationPolicyTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut-antiphon-server-hosting-tests/ | cut-18 | `/*/*/(SessionQueueAbandonTests*)/*` | SessionQueueAbandonTests | 0 failed | 1 | 4 | true | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut-antiphon-server-persistence-tests/ | cut-19 | `/*/*/(AppDbContextModelTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | AppDbContextModelTests, ReviewOutboxSchemaTests, ReviewTriggerCoverageStoreTests, ReviewTriggerStoreTests, SessionTranscriptSummaryMigrationInvariantTests | 0 failed | 1 | 5 | true | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut-antiphon-server-phonehome-tests/ | cut-20 | `/*/*/(PhoneHomeOutageMentionTests*)/*` | PhoneHomeOutageMentionTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut-antiphon-server-receiptscan-tests/ | cut-21 | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | LandNotificationDestinationUnitTests, LandReceiptScanCacheTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut-antiphon-server-sessionqueue-tests/ | cut-22 | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | SessionMessageQueuePhoneHomeDropTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | cut | tests/Antiphon.Server.TaskProgress.Tests -> bin-cut-antiphon-server-taskprogress-tests/ | cut-23 | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | TaskCompletionContinuationTests, TaskCompletionProgressPolicyTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | cut-24 | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | C0824WorkspaceSlotCustodyTests, C1677TempFamilyRegistryTests, ProcessSpawnLimitTests | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-25 | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | Fixed and impacted main classes | 0 failed | 41 | 60 | true | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-26 | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | AgentTaskLandHeldNotificationTests, AgentTaskLandNotificationParkFollowUpTests, AgentTaskLandNotificationPersistenceTests, AgentTaskLandNotificationReconcileLoadTests | 0 failed | 32 | 2 | true | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-27 | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | AgentTaskLandNotificationRecoveryTests, AgentTaskLandNotificationRescanTests, AgentTaskLandReceiptWatermarkSafetyTests, AgentTaskLandReceiptWatermarkTests | 0 failed | 104 | 6 | true | n/a |
| CP-merge-subset-tests-land-3 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-28 | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | AgentTaskLandAdmissionControlledTests, AgentTaskLandReceiptTests, LandRefusalDeliveryWitnessTests | 0 failed | 1 | 4 | true | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut-antiphon-tests-checkpoints/ | cut-29 | `/*/*/(CheckpointReceiptSafetyTests*)/*` | CheckpointReceiptSafetyTests | 0 failed | 10 | 3 | true | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-antiphon-tests-checkpoints-contracts/ | cut-30 | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | Portable checkpoint contracts including Linux file names | 0 failed | 1 | 4 | true | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-31 | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | Linux census and platform exclusions | 0 failed | 2 | 2 | true | n/a |
