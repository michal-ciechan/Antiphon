# Strict portable cut for rc/2026-12-23, attempt 7

Run **33 Linux rows across 21 projects** on server2 at `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5`. The first group has six `tests/Antiphon.Tests` rows. The second has 26 selected rows and one additional required Contracts row. Finish and validate the first group before starting the second. Use [CARD-2648](../orchestration-loop.md#rc-cut-receipts) and the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723).

**Stop on the first failure or refusal.** Record the exact message, run ID and partial evidence. A hard-linked esbuild refusal also stops the cut. No retries, cache changes, source edits, recovery, pushes or release operations. Leave any recovery to the caller. Keep the worktree private. Outside writes can invalidate the proof.

## What changed at this pin

The comparison base is `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`. Carry no passes from Impact run `23091e6c` or earlier cuts. Fresh `impacted-classes --merge-subset --range <base>..<pin> --json` yielded 11 portable invariant rows, 21 ordinary portable rows and two Windows rows. The migration selection applies. Windows strict run `20261223-123648-d0bd` validated 114 Contracts cases and nine anchored deletion cases, with no skips.

Attempt six stopped because the Linux bounded reader could not start its script host. Commit `e39c2598da2ae1a84be7c4ba207b2193a581adb5` is an ancestor of this pin and restores the build-only project reference and staged helper. The selector includes `CheckpointBoundedReaderTests` but omits `CheckpointContractDependencyTests`. The additional row `CP-cut-CheckpointContractDependencyTests` runs the latter on the same Contracts build. The 32 selected filters stay unchanged.

The separate `--release-uncapped` Impact selection is complete for 897 changed paths, 1,855 entries and 1,849 classes, including 905 owed-only entries, 44 portable filters and four Windows filters. These filters are for later qualification. The 68-entry expected-skip roster has canonical SHA-256 `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`. The Windows non-UTF-8 exclusion selects `CheckpointSourceStateTests` for Impact. Require its Linux witness below.

| Area | Coverage at the pin |
|---|---|
| Git long paths | Verified ancestor `fe40bc3a568dbbeffd148b433f1c7f51618cba0b` enables long paths for repository commands. Impact selects `RepoCommandExecutorTests`. |
| Release fixtures | `ReleaseGateFixture` and `FailedFirstArmCases` keep parallel suites within the ledger window. Keep fixtures isolated from an outer `ANTIPHON_RC_BUILD_MODE=selected`. C2607 restart summaries include terminal outcome and completion time. C487 parity covers chunk attempts. Impact selects `ReleaseGateRunTests`, `RcFailedFirstExecutionTests`, `C2607ImpactReleaseTests` and `NightlyTestsParityTests`. |
| Hosting and runners | The Hosting cut row covers `SessionQueueAbandonTests` with periodic recovery isolated in `AbandonWebAppFactory`. CARD-2676 confines runner children to fixture directories and disables persisted overrides. Impact selects `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`. Use isolated test runners only. |
| Output and discovery | ReceiptScan stages top-level census files. The ceiling is now fewer than 15,000 files. The lane census distinguishes nested fixtures. Check both changes in the main invariant row. |

## Prepare the assigned Linux worktree

Set `plan_sha` to the full task commit from the caller. Use its document only. Keep HEAD at the source pin. Run from the repository root in Bash. Use Node for scripts, never python3.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=95bba0b43df923f75d8920bf5df1f9eb0e8c66f5
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
git fetch origin refs/heads/feat/card-task-30680c72
test "$(git rev-parse FETCH_HEAD)" = "$plan_sha"
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut-linux-XXXXXXXX")
export ev pin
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
assert.equal(rows.length, 33)
assert.equal(new Set(rows.map(r => r.project)).size, 21)
const tsv = list => list.map(r => [r.id, r.project, r.filter].join('\t') + '\n').join('')
const selected = rows.filter(r => Number.isInteger(r.n)).sort((a,b) => a.n-b.n)
assert.equal(selected.length, 32)
const selector = tsv(selected)
const manifest = tsv(rows)
assert.equal(hash(selector), 'a44d46a81ec97b6a2de5154cc37d4bb6b89159ce3642e4e3755e136c56c82ead')
assert.equal(hash(manifest), 'e4c05e508eb82f5604851e52ab848d9ac1cd299d92720dfb0451cb24c820dde2')
fs.writeFileSync(dir + 'rows.tsv', selector)
fs.writeFileSync(dir + 'manifest-rows.tsv', manifest)
const groups = ['main', 'other'].map(name => {
  const batch = rows.filter(r => (r.project === 'tests/Antiphon.Tests') === (name === 'main'))
  assert.equal(batch.length, name === 'main' ? 6 : 27)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  return name + '\t' + batch.map(r => r.id).join(',') + '\n'
})
fs.writeFileSync(dir + 'groups.tsv', groups.join(''))
console.log('Verified 32 selected rows and 33 execution rows in two groups')
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

Each TSV record contains the ID, project and unescaped filter separated by tabs, encoded as UTF-8 with a final LF and no header or BOM. The leading number in Covers gives selector order. Check imported IDs, projects, filters, minimums and estimates against the table. The migration estimate of 60 minutes produces a 180-minute timeout advisory.

## Prepare each group

Use one warm worktree, native `bin/` and `obj/` outputs and one build at a time. Keep each direct build or test under its own slot. Keep original checkpoint runs under `.antiphon/checkpoints/` and all other evidence under `$ev`. Use fresh result paths for every discovery. Record leases and timed commands.

Before each group, build and list the tests for each project with an invariant row in that group. In the second group, first prepare E2E with `scripts/antiphon build-slot --label rc-client-ci -- npm --prefix client ci` if dependencies are missing, then `scripts/antiphon build-slot --label rc-client-build -- npm --prefix client run build`. Also include `tests/Antiphon.Tests.Checkpoints.Contracts` in second-group discovery for the required Linux checks. Use the following block once per such `project`.

```bash
diag="$ev/discovery/$(basename "$project")/diag"
results="$ev/discovery/$(basename "$project")/results"
mkdir -p "$diag" "$results"
scripts/antiphon build-slot --label rc-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts script host after build: %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$ev/contracts-host.sha256"
fi
scripts/antiphon build-slot --label rc-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"
```

**Verify the staged DLL after building Contracts and before running its rows.** Retain its path, hash and build log. A missing file stops the group. The checkpoint scheduler builds warm in the same output. Never stage the file by hand.

Use the pinned `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` reader in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` for complete multiline records. Retain assembly and diagnostic hashes. For each invariant row, match the exact project and `RepositoryInvariant` category and require nonempty discovery. Save the group's `inventory` JSON with `sourceSha` and a `rows` array of `id`, `project`, `filter` and all distinct expanded `uids`. Keep the Contracts witnesses separate from the invariant inventory.

## Run and validate

Set `group=main` for the first run and `group=other` for the second. Run each group once, longest estimates first. Use the default Linux width of two, with a shared build per project. The runner acquires its own leases. Omit `--serial` and `--total-timeout`.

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

Exit 75 means the run is active. Inspect the journal and row consoles. On a confirmed failure stop the owned checkpoint with `scripts/antiphon checkpoints stop "$run"` and await termination. While exit 75 persists use the following wait, never another run. A nonzero terminal result stops the cut.

```bash
test -n "$run"
rc=0
scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 60s 2>&1 | tee -a "$log" || rc=$?
printf 'run=%s exit=%s\n' "$run" "$rc"
```

Keep original `report.json`, `report.md`, project reports and `rows/<id>/run.trx` in `.antiphon/checkpoints/<run>`. Copy the same layout to a fresh `pack` per group, retaining the original paths inside reports. Set `report` to the original JSON path. On terminal success run both checks for each exact `id` while the original files are available.

```bash
args=(--expected-source-sha "$pin" --rows "$id")
if [[ $id == CP-invariants-* ]]; then
  args+=(--required-invariant-cases "$inventory")
fi
scripts/antiphon checkpoints validate --evidence "$report" "${args[@]}"
scripts/antiphon checkpoints validate --evidence "$pack/report.json" --verify-pack "${args[@]}"
```

Require strict clean source, verified builds with analyzers, exact filters, minimums and no missing UIDs. Match each skip by identity and reason to the pinned roster and report owed native coverage. A failed report supplies no credit. Retain any independent project reports from a failed group for the caller. Separate failed, interrupted, unexecuted and unproven green rows.

### Required Linux passes

Match compiled discovery to passing TRX cases. Any missing, failed or skipped case below stops the cut.

| Row | Required cases |
|---|---|
| `CP-invariants-tests` | `BuildOutputNestingTests.Own_output_stays_under_file_ceiling`, `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph` and `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder`. Report the file count if emitted. Label any independent count separately. |
| `CP-invariants-tests` | `TestLaneCategoryGuardTests.every_test_class_is_tagged_unit_xor_integration` and `TestLaneCategoryGuardTests.source_census_reports_the_real_untagged_class_among_fixture_text`. |
| `CP-merge-subset-antiphon.tests.checkpoints.contracts` | All three `CheckpointBoundedReaderTests` cases, including `C1381_Project_read_budget_excludes_startup_delay` and both `changed_readers_bound_fifo_and_exited_child_pipes` arguments. Also require `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read`. |
| `CP-cut-CheckpointContractDependencyTests` | `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`. |

Return a 33-row index with project, group, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give startup and wall seconds by group, build and slot timings. Compare with the per-project cut in `705a2307` where comparable. Flag groups over 30 minutes. Preserve original CHECKPOINT and CHECKPOINT-TIMING lines, project reports, discovery inventories, plan, TSVs, manifest and checksums. Guard the transfer directory with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` and report its archive path, size, SHA-256 and index path. Keep generated evidence out of Git.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(BootStallDetectionTests*)\|(C1514TaskLoadWindowTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(ReviewEvidenceRecoveryUnitTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TaskProgressGitFidelityTests*)\|(TestDbFixtureLifecycleTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 26 tests | 0 failed | 41 | 60 | false | n/a |
| CP-invariants-tests | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 11 Repository invariants | 0 failed | 1 | 15 | false | n/a |
| CP-merge-subset-tests-land-2 | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 28 tests-land-2 | 0 failed | 104 | 10 | false | n/a |
| CP-merge-subset-tests-land-3 | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | 29 tests-land-3 | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-tests-land-1 | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 27 tests-land-1 | 0 failed | 32 | 5 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | batch | tests/Antiphon.Tests -> bin-cut-11/ | merge-high-radius | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 32 ReleaseGatePlatformTests | 0 failed | 2 | 3 | false | n/a |
| CP-merge-subset-e2e | batch | tests/Antiphon.E2E -> bin-cut-02/ | merge-high-radius | `/*/*/(ContractSnapshotTests*)/*` | 13 e2e | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | batch | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-21/ | merge-high-radius | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 31 antiphon.tests.checkpoints.contracts | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | batch | tests/Antiphon.Migrations.Tests -> bin-cut-12/ | merge-high-radius | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 15 antiphon.migrations.tests | 0 failed | 1 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | batch | tests/Antiphon.Server.Persistence.Tests -> bin-cut-15/ | merge-high-radius | `/*/*/(AppDbContextModelTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 20 antiphon.server.persistence.tests | 0 failed | 1 | 8 | false | n/a |
| CP-invariants-antiphon.tests.invariants | batch | tests/Antiphon.Tests.Invariants -> bin-cut-10/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 10 Repository invariants | 0 failed | 1 | 7 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | batch | tests/Antiphon.Agents.Pty.Tests -> bin-cut-01/ | merge-high-radius | `/*/*/(ProcessSpawnLimitTests*)/*` | 12 antiphon.agents.pty.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | batch | tests/Antiphon.Messaging.Tests -> bin-cut-05/ | merge-high-radius | `/*/*/(InboxConversationMigrationTests*)/*` | 14 messaging | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | batch | tests/Antiphon.Resilience.Tests -> bin-cut-07/ | merge-high-radius | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 16 antiphon.resilience.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | batch | tests/Antiphon.Server.AgentTui.Tests -> bin-cut-13/ | merge-high-radius | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 17 antiphon.server.agenttui.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | batch | tests/Antiphon.Server.Git.Tests -> bin-cut-08/ | merge-high-radius | `/*/*/(GitIndexLockTests*)/*` | 18 antiphon.server.git.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | batch | tests/Antiphon.Server.Hosting.Tests -> bin-cut-14/ | merge-high-radius | `/*/*/(SessionQueueAbandonTests*)/*` | 19 antiphon.server.hosting.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | batch | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut-16/ | merge-high-radius | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 21 antiphon.server.phonehome.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | batch | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut-17/ | merge-high-radius | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 22 antiphon.server.receiptscan.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | batch | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut-18/ | merge-high-radius | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 23 antiphon.server.sessionqueue.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.taskprogress.tests | batch | tests/Antiphon.Server.TaskProgress.Tests -> bin-cut-19/ | merge-high-radius | `/*/*/(TaskCompletionContinuationTests*)\|(TaskCompletionProgressPolicyTests*)/*` | 24 antiphon.server.taskprogress.tests | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | batch | tests/Antiphon.SessionRunner.Tests -> bin-cut-09/ | merge-high-radius | `/*/*/(C0824WorkspaceSlotCustodyTests*)\|(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | 25 sessionrunner | 0 failed | 1 | 5 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | batch | tests/Antiphon.Agents.Pty.Tests -> bin-cut-01/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 1 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | batch | tests/Antiphon.E2E -> bin-cut-02/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 2 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | batch | tests/Antiphon.GitInProcess.Tests -> bin-cut-03/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 3 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | batch | tests/Antiphon.MarkdownPdf.Tests -> bin-cut-04/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 4 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | batch | tests/Antiphon.Messaging.Tests -> bin-cut-05/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 5 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | batch | tests/Antiphon.PtyHost.Tests -> bin-cut-06/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 6 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | batch | tests/Antiphon.Resilience.Tests -> bin-cut-07/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 7 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | batch | tests/Antiphon.Server.Git.Tests -> bin-cut-08/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 8 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | batch | tests/Antiphon.SessionRunner.Tests -> bin-cut-09/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | 9 Repository invariants | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | batch | tests/Antiphon.Tests.Checkpoints -> bin-cut-20/ | merge-high-radius | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 30 antiphon.tests.checkpoints | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | batch | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut-21/ | merge-high-radius | `/*/*/CheckpointContractDependencyTests/*` | Extra required host dependency check | 0 failed | 1 | 1 | false | n/a |
