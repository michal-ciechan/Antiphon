# Portable cut for rc/2026-12-23, attempt 6

Run **32 rows in two strict groups** on native server2 Linux. The first group has six rows from `tests/Antiphon.Tests`. The second has 26 rows from 20 other projects. Use one warm worktree at `97e819f2a5d09cecbd19de73d0b6b3e9ec033c4d` throughout. The transfer commit supplies this document only.

**Stop on the first failure or refusal.** Save the exact message, run ID and partial evidence. No retry, recovery, cache changes, source repair or push is authorized. A hard-linked esbuild refusal also stops this attempt. The caller controls any recovery and the rc ref. Do not launch qualification, tag, publish or promote.

## Selection and prior failures

The comparison base is `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`. Start with zero carry from Impact run `23091e6c` and prior cut attempts. The new `--merge-subset` selection includes migrations, 11 portable invariant rows, 21 other portable rows and two Windows rows. Windows run `20261223-103948-d130` validated the two Contracts rows at this pin with 114 and 9 passes. Keep the portable Contracts filter intact.

The separate `--release-uncapped` Impact selection is complete for 847 changed paths, 1,837 entries and 1,831 classes, including 920 owed-only entries. Its 43 portable and four Windows filters belong to subsequent qualification. The 68-entry expected-skip roster has canonical SHA-256 `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`. Its new Windows exclusion selects `CheckpointSourceStateTests` for Impact. Require `untracked_non_utf8_name_is_never_read` to pass on Linux in the portable Contracts row.

Check compiled discovery and passing TRX results for the following methods within `CP-invariants-tests`. Count each once.

| Method | Evidence needed at this pin |
|---|---|
| `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` | Attempt 5 saw 10,399 files. This pin raises the strict bound to fewer than 15,000 after the ReceiptScan census change to top-level staging. Report the count if the test emits one. Label any separate filesystem count as an observation. |
| `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph` | Verify the refreshed land graph after the ReceiptScan glob and project splits. |
| `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` | Require the full comparison against the committed index. |
| `TestLaneCategoryGuardTests.every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text` | Confirm the lane census handles nested fixtures. |

The Hosting row covers `SessionQueueAbandonTests` with periodic recovery isolated in `AbandonWebAppFactory`. The ReceiptScan and TaskProgress rows cover the split services. These further fixes are included in the pin and the Impact selection. Keep the cut table scoped to the selector.

- CARD-2673 commit `fe40bc3a568dbbeffd148b433f1c7f51618cba0b` is a verified ancestor. Git repository commands use long paths. Impact includes `RepoCommandExecutorTests`.
- `ReleaseGateFixture` and `FailedFirstArmCases` model parallel suites to keep timestamps inside the ledger window as suites grow. Keep fixture runs isolated from inherited `ANTIPHON_RC_BUILD_MODE=selected`. The C2607 restart summaries now include terminal outcome and completion time. C487 parity accounts for chunk-attempt files. Impact includes `ReleaseGateRunTests`, `RcFailedFirstExecutionTests`, `C2607ImpactReleaseTests` and `NightlyTestsParityTests`.
- CARD-2676 confines runner children to fixture directories and disables persisted overrides. Use isolated test runners only. Impact includes `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`.

## Prepare the Linux worktree

Follow [strict cut receipts](../orchestration-loop.md#rc-cut-receipts) and [checkpoint execution](../testing-and-build.md#checkpoint-runner-tool-card-0723). Set `plan_sha` to the full transfer commit from the caller before running this Bash block. Keep the worktree private. Concurrent outside writes are unsupported.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
export pin=97e819f2a5d09cecbd19de73d0b6b3e9ec033c4d
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
cd "$(git rev-parse --show-toplevel)"
test "$(uname -s)" = Linux
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
test -n "$plan_sha"
git fetch origin refs/heads/feat/card-task-4a8b111e
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut-linux-XXXXXXXX")
export ev
git show "$plan_sha:docs/rc-cut-plan/portable-checkpoints.md" > "$ev/portable-checkpoints.md"
node <<'NODE'
const fs = require('node:fs')
const assert = require('node:assert/strict')
const hash = s => require('node:crypto').createHash('sha256').update(s).digest('hex')
const dir = process.env.ev + '/'
const rows = fs.readFileSync(dir + 'portable-checkpoints.md', 'utf8').split(/\r?\n/)
  .filter(line => line.startsWith('| CP-')).map(line => {
    const [id,, build,, quoted, covers,,, minutes, serial] = line.slice(2).split(' | ')
    assert.equal(serial, 'false')
    const project = build.split(' -> ')[0]
    const filter = quoted.slice(1, -1).replaceAll('\\|', '|')
    return {id, project, filter, n: parseInt(covers, 10), minutes: Number(minutes)}
  })
assert.equal(rows.length, 32)
assert.equal(new Set(rows.map(r => r.project)).size, 21)
const asTsv = list => list.map(r => [r.id, r.project, r.filter].join('\t') + '\n').join('')
const selector = asTsv([...rows].sort((a,b) => a.n-b.n))
const manifest = asTsv(rows)
assert.equal(hash(selector), '5e97e420dcd37f78d3b68403966b949d120c32fd1913e848e92b5925eb61123f')
assert.equal(hash(manifest), 'c9249320059218fe0e3809e29ed17746213fe1c4d2c3f3dac3e8b05079c31cb8')
fs.writeFileSync(dir + 'rows.tsv', selector)
fs.writeFileSync(dir + 'manifest-rows.tsv', manifest)
const groups = ['main', 'other'].map(name => {
  const batch = rows.filter(r => (r.project === 'tests/Antiphon.Tests') === (name === 'main'))
  assert.equal(batch.length, name === 'main' ? 6 : 26)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  return name + '\t' + batch.map(r => r.id).join(',') + '\n'
})
fs.writeFileSync(dir + 'groups.tsv', groups.join(''))
console.log('32 rows, 21 projects, two groups, both SHA-256 digests verified')
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

Each TSV row is the UTF-8 ID, project and unescaped filter joined with tabs and terminated by LF, without a header or BOM. The leading number in Covers preserves selector order for `rows.tsv`. The table and `manifest-rows.tsv` use descending estimates within each group. Check the imported IDs, projects, filters and minimums against the table. The 60-minute migration estimate yields a 180-minute timeout advisory.

## Discover, run and validate each group

Process `main` first. Finish and validate it before starting `other`. Use one build at a time, default `bin/` and `obj/` outputs and a separate build slot per direct command. Leave warm outputs in place. Keep all manifests, logs, inventories and transfer files under `$ev` and the original runs in this worktree's `.antiphon/checkpoints/`.

1. Before the second group's E2E work, use `scripts/antiphon build-slot --label rc-client-ci -- npm --prefix client ci` if dependencies are missing. Rebuild the bundle with `scripts/antiphon build-slot --label rc-client-build -- npm --prefix client run build`.
2. Before each group, capture compiled discovery for every project with a `CP-invariants-*` row in that group. Use the pinned source, with fresh per-project diagnostic and results directories. For each such `project` run the following commands.

```bash
diag="$ev/discovery/${project##*/}/diag"
results="$ev/discovery/${project##*/}/results"
mkdir -p "$diag" "$results"
scripts/antiphon build-slot --label rc-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo
scripts/antiphon build-slot --label rc-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"
```

Keep assembly and diagnostic hashes. Parse complete records with the pinned `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to retain multiline cases. Match the `RepositoryInvariant` category exactly. Save the group's `$inventory` JSON with `sourceSha` and a `rows` array containing `id`, `project`, `filter` and all distinct expanded `uids` for each invariant row. Require nonempty matches.

3. Set `group` to the current group name and run once. The scheduler takes its own leases and shares one build per project. Use the Linux default of two concurrent rows. Omit `--serial` and `--total-timeout`.

```bash
ids=$(awk -F '\t' -v group="$group" '$1 == group {print $2}' "$ev/groups.tsv")
test -n "$ids"
log="$ev/$group.log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --strict-source --analyzers \
  --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
printf 'run=%s exit=%s\n' "$run" "$rc"
```

On exit 75 check the journal and console. On a confirmed failure stop the active owned run with `scripts/antiphon checkpoints stop "$run"` and await its terminal state. Repeat this wait only while exit 75 persists. Any nonzero terminal exit stops the attempt. Never start the next group after a failure.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee -a "$log" || rc=$?
printf 'run=%s exit=%s\n' "$run" "$rc"
```

4. On terminal success preserve the original `report.json`, `report.md`, project reports and `rows/<id>/run.trx` under `$PWD/.antiphon/checkpoints/$run`. Copy these into the same layout under a fresh `$pack` per group. Leave embedded paths intact. Set `report` to the original report path. For each exact `id` run both checks while the original files remain available.

```bash
args=(--expected-source-sha "$pin" --rows "$id")
if [[ $id == CP-invariants-* ]]; then
  args+=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" "${args[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack "${args[@]}"
```

Require strict clean source, verified builds with analyzers, exact selections and no missing UIDs. Check skips against the pinned roster by case and reason, and report any native coverage owed. A failed report gives no credit. For a failed group retain independent project reports for the caller to assess under CARD-2648. Identify failed, unexecuted and unproven green rows separately.

5. Return an index covering all 32 IDs with project, group, run, report, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give startup and wall time per group, build and slot times, and compare with the previous per-project runs where comparable. Flag any group over 30 minutes. Preserve original CHECKPOINT and CHECKPOINT-TIMING lines, discovery inventory, plan, TSVs, manifest and checksums. Guard the transfer directory with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"`. Return its archive path, size, SHA-256 and index path. Keep generated evidence out of Git.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 26 Main fixed and impacted classes with migrations | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 11 Main repository invariants, including the three previous failures | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-tests-land-2 | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 28 Land recovery, rescan and watermarks | 0 failed | 104 | 10 | false | n/a |
| CP-merge-subset-tests-land-3 | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | 29 Land admission, receipts and refusal delivery | 0 failed | 1 | 7 | false | n/a |
| CP-merge-subset-tests-land-1 | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 27 Land notifications and persistence | 0 failed | 32 | 5 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | batch | tests/Antiphon.Tests -> bin-rc-antiphon-tests/ | merge-high-radius | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 32 Platform policy and Linux census | 0 failed | 2 | 3 | false | n/a |
| CP-merge-subset-e2e | batch | tests/Antiphon.E2E -> bin-rc-antiphon-e2e/ | merge-high-radius | `/*/*/(ContractSnapshotTests*)/*` | 13 Contract snapshots | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | batch | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-rc-antiphon-tests-checkpoints-contracts/ | merge-high-radius | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 31 Checkpoint contracts and Linux filename test | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | batch | tests/Antiphon.Migrations.Tests -> bin-rc-antiphon-migrations-tests/ | merge-high-radius | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 15 Migration history and downgrade | 0 failed | 1 | 7 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | batch | tests/Antiphon.Server.Persistence.Tests -> bin-rc-antiphon-server-persistence-tests/ | merge-high-radius | `/*/*/(AppDbContextModelTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 20 Persistence model and stores | 0 failed | 1 | 7 | false | n/a |
| CP-invariants-antiphon.tests.invariants | batch | tests/Antiphon.Tests.Invariants -> bin-rc-antiphon-tests-invariants/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 10 Server-free repository invariants | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | batch | tests/Antiphon.Agents.Pty.Tests -> bin-rc-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*/(ProcessSpawnLimitTests*)/*` | 12 Antiphon.Agents.Pty.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | batch | tests/Antiphon.Messaging.Tests -> bin-rc-antiphon-messaging-tests/ | merge-high-radius | `/*/*/(InboxConversationMigrationTests*)/*` | 14 Inbox migration | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | batch | tests/Antiphon.Resilience.Tests -> bin-rc-antiphon-resilience-tests/ | merge-high-radius | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 16 Antiphon.Resilience.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | batch | tests/Antiphon.Server.AgentTui.Tests -> bin-rc-antiphon-server-agenttui-tests/ | merge-high-radius | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 17 Antiphon.Server.AgentTui.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | batch | tests/Antiphon.Server.Git.Tests -> bin-rc-antiphon-server-git-tests/ | merge-high-radius | `/*/*/(GitIndexLockTests*)/*` | 18 Antiphon.Server.Git.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | batch | tests/Antiphon.Server.Hosting.Tests -> bin-rc-antiphon-server-hosting-tests/ | merge-high-radius | `/*/*/(SessionQueueAbandonTests*)/*` | 19 Antiphon.Server.Hosting.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | batch | tests/Antiphon.Server.PhoneHome.Tests -> bin-rc-antiphon-server-phonehome-tests/ | merge-high-radius | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 21 Antiphon.Server.PhoneHome.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | batch | tests/Antiphon.Server.ReceiptScan.Tests -> bin-rc-antiphon-server-receiptscan-tests/ | merge-high-radius | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 22 Antiphon.Server.ReceiptScan.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | batch | tests/Antiphon.Server.SessionQueue.Tests -> bin-rc-antiphon-server-sessionqueue-tests/ | merge-high-radius | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 23 Antiphon.Server.SessionQueue.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | batch | tests/Antiphon.Server.TaskProgress.Tests -> bin-rc-antiphon-server-taskprogress-tests/ | merge-high-radius | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | 24 Antiphon.Server.TaskProgress.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | batch | tests/Antiphon.SessionRunner.Tests -> bin-rc-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 25 Antiphon.SessionRunner.Tests impacted classes | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | batch | tests/Antiphon.Agents.Pty.Tests -> bin-rc-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 01 Antiphon.Agents.Pty.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | batch | tests/Antiphon.E2E -> bin-rc-antiphon-e2e/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 02 Antiphon.E2E invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | batch | tests/Antiphon.GitInProcess.Tests -> bin-rc-antiphon-gitinprocess-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 03 Antiphon.GitInProcess.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | batch | tests/Antiphon.MarkdownPdf.Tests -> bin-rc-antiphon-markdownpdf-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 04 Antiphon.MarkdownPdf.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | batch | tests/Antiphon.Messaging.Tests -> bin-rc-antiphon-messaging-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 05 Antiphon.Messaging.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | batch | tests/Antiphon.PtyHost.Tests -> bin-rc-antiphon-ptyhost-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 06 Antiphon.PtyHost.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | batch | tests/Antiphon.Resilience.Tests -> bin-rc-antiphon-resilience-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 07 Antiphon.Resilience.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | batch | tests/Antiphon.Server.Git.Tests -> bin-rc-antiphon-server-git-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 08 Antiphon.Server.Git.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | batch | tests/Antiphon.SessionRunner.Tests -> bin-rc-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 09 Antiphon.SessionRunner.Tests invariants | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | batch | tests/Antiphon.Tests.Checkpoints -> bin-rc-antiphon-tests-checkpoints/ | merge-high-radius | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 30 Checkpoint receipt safety | 0 failed | 10 | 3 | false | n/a |
