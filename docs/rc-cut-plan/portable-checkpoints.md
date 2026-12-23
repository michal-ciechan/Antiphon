# Portable checkpoints for rc/2026-12-23, attempt 4

Run **31 rows in 21 project groups** on native server2 Linux. Keep HEAD at **`daee0b8e4a2eda2ac3e66ecc455de2788ae61389`**. The task branch carrying this plan is for file transfer only.

**Stop on the first failure or refusal.** Preserve the exact message and partial evidence. No retry, recovery, cache changes, source repair, push to rc, qualification launch, tag, publication or promotion is authorized. A failure in C2607 or C487 also stops this attempt. Keep the worktree private to this run. Concurrent outside writes are unsupported.

## Selection and changes at this pin

Both selectors ran on the comparison range `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff..daee0b8e4a2eda2ac3e66ecc455de2788ae61389`. Start with zero carry. Discard all earlier credit, including failed Impact run `23091e6c` and Linux attempts `86ea167d` and `fd5b047e`.

- `impacted-classes --merge-subset --range` selected 11 repository invariant rows and 20 ordinary portable rows. The table preserves that order. The sole `windowsFilters` entry, `CP-merge-windows-antiphon.tests.checkpoints.contracts`, belongs to the desktop. The migration selection includes the Messaging and Migrations projects.
- The separate `impacted-classes --release-uncapped --range` selection for subsequent Impact qualification is complete. It covers 1,741 entries for 1,735 classes, including 937 owed-only entries, with 41 portable and four Windows filters. Those filters do not add cut rows.
- The 68-entry expected skip roster has digest `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`. The Windows entry for `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` selects the class through Impact's roster change. Require the Linux case in the Contracts row. The Windows allowance gives no Linux exemption.

| Change | Evidence to retain |
|---|---|
| The pin stages only top-level ReceiptScan census files in the main test output. Stale warm output can still exceed the limit. | In `CP-invariants-tests` require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` in discovery and passing TRX. The limit is strictly below 10,000 files. Record the observed file count. Keep the dedicated ReceiptScan row for the scan and notification tests. |
| The land graph and derived index were corrected after the first Linux attempt. | Require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph` and `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` in discovery and passing TRX for `CP-invariants-tests`. Count each once. |
| CARD-2673 enables Git long paths. Commit `fe40bc3a568dbbeffd148b433f1c7f51618cba0b` is an ancestor of the pin. | Impact selects `RepoCommandExecutorTests`. Use isolated fixture paths. |
| `ReleaseGateFixture` and `FailedFirstArmCases` keep chunk timestamps inside their ledger windows as the suite count grows. The C2607 restart and C487 parity and self-hop fixtures isolate inherited `ANTIPHON_RC_BUILD_MODE=selected`. The Windows restart summaries now include terminal outcome and completion time. C487 parity accounts for chunk-attempt files. | Impact selects `ReleaseGateRunTests`, `RcFailedFirstExecutionTests`, `C2607ImpactReleaseTests` and `NightlyTestsParityTests`. Keep the exact cut filters below. |
| `AbandonWebAppFactory` isolates periodic recovery. The lane census now assigns tests to the correct declaring class for nested fixtures. | Check `SessionQueueAbandonTests` in Hosting and `TestLaneCategoryGuardTests` in the main invariant row. |
| CARD-2676 confines real runner children to their fixture directories and disables persisted overrides. | Impact selects `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`. Use isolated test runners only. |

## Prepare the worktree

Follow [strict cut receipts](../orchestration-loop.md#rc-cut-receipts), [checkpoint execution](../testing-and-build.md#checkpoint-runner-tool-card-0723) and [release gates](../release-gates.md). Use a fresh evidence directory inside this worktree. Keep all manifests, inventories, previews, receipts and archives there or in the runner's own worktree-local results directory. Use Node for data processing. In Bash, set `plan_sha` to the full transfer commit supplied by the caller.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
export pin=daee0b8e4a2eda2ac3e66ecc455de2788ae61389
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
cd "$(git rev-parse --show-toplevel)"
test "$(uname -s)" = Linux
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
git diff --quiet HEAD --
test -n "$plan_sha"
git fetch origin refs/heads/feat/card-task-a05703f8
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut-linux-XXXXXXXX")
export ev
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
node <<'NODE'
const fs = require('node:fs'), assert = require('node:assert/strict')
const dir = process.env.ev
const lines = fs.readFileSync(dir+'/portable-checkpoints.md','utf8').split(/\r?\n/)
const groups = new Map()
const rows = lines.filter(line => line.startsWith('| CP-')).map(line => {
  const [id,,build,,quoted] = line.slice(2).split(' | ')
  const project = build.split(' -> ')[0]
  const filter = quoted.slice(1,-1).replaceAll('\\|','|')
  if (!groups.has(project)) groups.set(project,[])
  groups.get(project).push(id)
  return [id,project,filter].join('\t')+'\n'
}).join('')
assert.equal(require('node:crypto').createHash('sha256').update(rows).digest('hex'),
  '9d1af3ba2e802ef1ede2a207861f228b2e08d14e0acb8a4753cf3aaf1c703a17')
assert.equal(groups.size,21)
fs.writeFileSync(dir+'/rows.tsv',rows)
fs.writeFileSync(dir+'/groups.tsv',Array.from(groups,([p,ids])=>p+'\t'+ids.join(',')+'\n').join(''))
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

The ordered SHA-256 above covers UTF-8 records without a BOM or header. Each record contains the ID, project and unescaped filter separated by tabs and ends with LF. Compare all 31 imported rows and their build mappings with `rows.tsv`. An import refusal ends the attempt.

## Execute and validate each project

1. Read `groups.tsv` in order as a project and its nonempty comma-separated IDs. Run one group at a time. Use native `bin/` and `obj/` with one shared checkpoint build per project. Leave existing outputs and shared caches alone. A hard-linked esbuild refusal or output limit failure requires separate handling by the caller.
2. Before E2E, prepare fresh `client/dist` at the pin. For missing dependencies run `scripts/antiphon build-slot --label rc-client-ci -- npm --prefix client ci`. Build separately with `scripts/antiphon build-slot --label rc-client-build -- npm --prefix client run build`.
3. Before each of the 11 invariant groups, capture compiled discovery at the clean pin. Create fresh project-specific `diag` and `results` directories under `$ev`. Use separate leases for `scripts/antiphon build-slot --label rc-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo` and `scripts/antiphon build-slot --label rc-discovery-list -- dotnet run --project "$project" --no-build -- --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"`. Retain assembly and diagnostic hashes. Use the pinned `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` reader in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to preserve multiline records. Select all nodes with category `RepositoryInvariant`. Keep a JSON inventory containing `sourceSha` and a `rows` array with `id`, `project`, `filter` and nonempty, distinct expanded `uids`. Keep raw diagnostics private.
4. Run the following block once for that project's `$ids`. The checkpoint runner takes its own leases. Exit 75 continues the same run. Inspect live row output at each wait. On the first confirmed test failure stop the owned checkpoint run with `scripts/antiphon checkpoints stop "$run"` if still active, await its terminal state and preserve the exact failure. Never continue into another group after failure.

```bash
test -n "$ids"
log="$ev/$(basename "$project").log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --strict-source --analyzers --serial \
  --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
printf 'run=%s exit=%s\n' "$run" "$rc"
```

   Only on exit 75, inspect the active row's console and journal, then repeat this wait while the run remains healthy.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee -a "$log" || rc=$?
printf 'run=%s exit=%s\n' "$run" "$rc"
```

   On terminal exit 0 use `report="$PWD/.antiphon/checkpoints/$run/report.json"`. Any other terminal exit ends this attempt.

5. Keep the original reports, logs and TRX. Copy `report.json`, `report.md` and `rows/<id>/run.trx` into a separate pack per run, preserving paths in the reports. Run `scripts/antiphon checkpoints guard-evidence --evidence "$pack"`.
6. Before moving on, validate every ID with `scripts/antiphon checkpoints validate --evidence "$report" --expected-source-sha "$pin" --rows "$id"`. Validate the copy with `--evidence "$pack/report.json" --verify-pack`. Add `--required-invariant-cases "$inventory"` to both calls for each invariant while the original paths exist. Require strict clean source for the report, build and row, verified build provenance, analyzers on, exact filters, floors and matching TRX identities. Report missing or extra UIDs. Identify every skip by test ID, platform and reason. Unexpected skips are failures.

## Return evidence

Account for all 31 IDs in an index with project, run ID, report path, executed, passed, failed, skipped, wall seconds, missing UIDs and validation outcomes. A failed report grants no credit to any sibling. Separate failed rows, green rows without valid proof and unstarted rows. Preserve original CHECKPOINT and CHECKPOINT-TIMING lines. Include the plan, both TSVs, manifest, inventories, validation logs, checksums and guarded packs in a private transfer archive. Return its absolute path, byte size and SHA-256, the index and the evidence root. Exclude secrets, caches and build outputs. Keep tracked files clean and HEAD pinned.

### Performance budget

Share expensive fixtures once per assembly. Record slot wait, discovery, startup, build, test and teardown phases, row and project wall times, and total wall time. Retain per-test timings and mark unavailable measures unknown. Flag any selection or group over 30 minutes for the orchestrator's Debug follow-up with membership, pin, host load and run ID. The previous partial run `fd5b047e` already exceeded 30 minutes overall. Time each group separately.

Estimates are provisional from the project and row timings in `705a2307` and `fd5b047e`. The [migration rule](../orchestration-loop.md#rc-cut-receipts) sets the main ordinary row to 60 minutes. The importer warns on the resulting 180-minute row timeout. Record actuals in this attempt for CARD-1404 and the importer exception under CARD-1720. Keep the runner's finite admission and execution limits, with no extensions or retries.

## Verification design

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | cut-1 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | cut-2 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 5 | true | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut-antiphon-gitinprocess-tests/ | cut-3 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 4 | true | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut-antiphon-markdownpdf-tests/ | cut-4 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | cut-5 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut-antiphon-ptyhost-tests/ | cut-6 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | cut-7 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 5 | true | n/a |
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
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-antiphon-tests-checkpoints-contracts/ | cut-30 | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | Portable checkpoint contracts | 0 failed | 1 | 4 | true | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-31 | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | Linux census and platform exclusions | 0 failed | 2 | 2 | true | n/a |
