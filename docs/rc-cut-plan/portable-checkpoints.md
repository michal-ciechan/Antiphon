# Portable cut checkpoints for rc/2026-12-23

Run **26 rows across 17 projects** on server2 Linux at `d954d954dc5934509b2721a15aa396679f8c84bb`. Keep that commit checked out. The separate plan commit is only a way to transfer this file.

## What the pin selects

Both selections use `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff..d954d954dc5934509b2721a15aa396679f8c84bb`. Discard all earlier run credit, including run `23091e6c` and the failed Linux attempt `86ea167d`.

- `impacted-classes --merge-subset --range` returned 11 repository invariant rows, 15 other portable rows and zero Windows rows. The table preserves the selector order. The ReceiptScan split moves `LandReceiptScanCacheTests` to its own project with `LandNotificationDestinationUnitTests`. The third main land row now contains only `AgentTaskLandReceiptTests` and `LandRefusalDeliveryWitnessTests`.
- The independent `--release-uncapped` selection for later Impact qualification is complete. It has 857 entries for 852 classes, including 271 owed-only entries. Its one Windows filter belongs to that later run. Do not launch Impact from this plan.
- The 68-entry expected platform skip roster has digest `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`. The new allowance for `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` applies only on Windows. Impact selects that class through the roster change. No Linux skip is authorized by that entry.

| Change at this pin | Where to check it |
|---|---|
| The land graph and derived index changed after the first Linux attempt. | Require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph` and `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` in both discovery and passing TRX for `CP-invariants-tests`. Count each once. |
| CARD-2673 enabled Git long paths. Commit `fe40bc3a568dbbeffd148b433f1c7f51618cba0b` is an ancestor of this pin. | Impact selects `RepoCommandExecutorTests`. Keep the checkout and fixtures isolated. |
| `ReleaseGateFixture` and `FailedFirstArmCases` keep chunk times inside the ledger window as suites grow. C2607 restart and C487 parity and self-hop fixtures isolate the outer `ANTIPHON_RC_BUILD_MODE=selected` setting. | Impact selects the release, failed-first and nightly tests. The known Windows C2607 dispatch-count and C487 chunk-attempt discrepancies are separate work. Leave this cut list unchanged. |
| `AbandonWebAppFactory` isolates periodic recovery. The lane census associates nested tests with their declaring class. | The Hosting row includes `SessionQueueAbandonTests`. The main invariant row includes `TestLaneCategoryGuardTests`. |
| CARD-2676 confines runner children to their fixture directories and disables persisted overrides. | Impact selects `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`. Use only isolated test runners. |

## Prepare the Linux worktree

Follow [strict cut receipts](../orchestration-loop.md#rc-cut-receipts), [checkpoint execution](../testing-and-build.md#checkpoint-runner-tool-card-0723) and [release gates](../release-gates.md). **Stop on the first failure or refusal** and preserve the exact output and partial evidence. No recovery, repair, cache surgery, branch change, publication or qualification is authorized. Keep the worktree and evidence private to this run. Concurrent outside writes are unsupported.

Set `plan_sha` to the full plan commit from the dispatch. In Bash, fetch that branch as data and save the plan under a fresh evidence root. Use Node for the inventory. The ordered SHA-256 covers UTF-8 rows with no header or BOM, tab-separated ID, project and unescaped filter, each terminated by LF.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
export pin=d954d954dc5934509b2721a15aa396679f8c84bb
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
cd "$(git rev-parse --show-toplevel)"
test "$(uname -s)" = Linux
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
git diff --quiet HEAD --
test -n "$plan_sha"
git fetch origin refs/heads/feat/card-task-7e3e7e77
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
  '93ef5bd38c08a328ec60f8346532bd2bfdf7ec1026850f0c797c7637e117a339')
assert.equal(groups.size,17)
fs.writeFileSync(dir+'/rows.tsv',rows)
fs.writeFileSync(dir+'/groups.tsv',Array.from(groups,([p,ids])=>p+'\t'+ids.join(',')+'\n').join(''))
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

## Execute one project at a time

1. Confirm import accepted all 26 rows. Keep the manifest, discovery, logs and all other outputs inside this worktree. Use standard warm `bin/` and `obj/`. The build names in the table identify receipts. Leave shared caches alone. An output limit or hard-linked esbuild refusal ends this attempt.
2. Before E2E, build fresh `client/dist` at the pin. If dependencies are missing, use `scripts/antiphon build-slot --label rc-client-ci -- npm --prefix client ci`. Build separately with `scripts/antiphon build-slot --label rc-client-build -- npm --prefix client run build`.
3. Read each line of `groups.tsv` as `project` and a nonempty comma-separated `ids`. Before each invariant group, capture compiled discovery at the clean pin. Use fresh project-specific `diag` and `results` directories inside `$ev`. Run `dotnet build "$project" -nodeReuse:false --nologo` and `dotnet run --project "$project" --no-build -- --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"` under **separate** `scripts/antiphon build-slot --label <label> --` leases. Retain the assembly and diagnostic hashes. Use the pinned `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` reader to preserve multiline records. Select every node with category `RepositoryInvariant`. Save JSON with `sourceSha` and a `rows` array containing `id`, `project`, `filter` and the nonempty, distinct expanded `uids` for each invariant. Keep the original discovery logs private.
4. Run the following block once per project. The checkpoint runner leases its own slots and shares one build across the selected rows. Wait for a terminal report. Exit 75 continues the same run. Finish validation before beginning another project.

```bash
test -n "$ids"
log="$ev/$(basename "$project").log"
rc=0
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --strict-source --analyzers --serial \
  --expected-source-sha "$pin" --max-wait 570s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
while [ "$rc" = 75 ]; do
  test -n "$run"
  rc=0
  scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 570s 2>&1 | tee -a "$log" || rc=$?
done
test "$rc" = 0 || exit "$rc"
test -n "$run"
report="$PWD/.antiphon/checkpoints/$run/report.json"
```

## Validate and report

- Retain each original `report.json`, `report.md`, build and execution logs, and `rows/<id>/run.trx`. Copy the reports and row TRX files with the same layout into a separate pack per run. Preserve the original absolute paths in the reports. Run `scripts/antiphon checkpoints guard-evidence --evidence "$pack"`.
- For each ID, run `scripts/antiphon checkpoints validate --evidence "$report" --expected-source-sha "$pin" --rows "$id"`. Validate the copy with `--evidence "$pack/report.json"` and `--verify-pack`. On both calls for each invariant add `--required-invariant-cases "$inventory"` while the original paths exist. Require strict clean source on the report, build and row, analyzers on, verified build provenance, exact filters and floors, and no missing or extra invariant UIDs. Identify every skip by test ID, platform and reason. Treat unexpected skips as failures.
- A failed report gives no credit to any sibling. On failure separate failed rows, green rows without valid proof and unstarted IDs. Report the exact message, exit, run ID and evidence paths. Do not start a further group or retry.
- Return an index covering all 26 IDs with executed, passed, failed and skipped counts, missing UIDs, validator results, run IDs, paths and timings. Retain original CHECKPOINT and CHECKPOINT-TIMING lines. Include the plan, manifest, inventories, both TSVs, validation logs, checksums and guarded packs in a private transfer archive. Give its absolute path, size and SHA-256. Exclude credentials, caches and build outputs. Leave tracked files clean and HEAD at the pin.

### Performance budget

Keep expensive fixtures shared and run all 17 groups serially. The previous seven-row main group took 24 minutes plus discovery, 30m06s overall. Record slot wait, startup, discovery, build, row, project and total wall times separately, with available fixture and test phases. Mark missing timings unknown. Flag any selection or group over 30 minutes for the orchestrator's Debug follow-up with the exact membership, pin, host load and run ID. No automatic reruns.

## Verification design

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | cut-1 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 4 | true | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | cut-2 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 6 | true | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut-antiphon-gitinprocess-tests/ | cut-3 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 5 | true | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut-antiphon-markdownpdf-tests/ | cut-4 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut-antiphon-messaging-tests/ | cut-5 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut-antiphon-ptyhost-tests/ | cut-6 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 2 | true | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut-antiphon-resilience-tests/ | cut-7 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 6 | true | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut-antiphon-server-git-tests/ | cut-8 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 3 | true | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | cut-9 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 4 | true | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut-antiphon-tests-invariants/ | cut-10 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 5 | true | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-11 | `/*/*/*/*[Category=RepositoryInvariant]` | All discovered repository invariants | 0 failed | 1 | 15 | true | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut-antiphon-agents-pty-tests/ | cut-12 | `/*/*/(ProcessSpawnLimitTests*)/*` | ProcessSpawnLimitTests | 0 failed | 1 | 1 | true | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut-antiphon-e2e/ | cut-13 | `/*/*/(ContractSnapshotTests*)/*` | ContractSnapshotTests | 0 failed | 5 | 3 | true | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut-antiphon-server-hosting-tests/ | cut-14 | `/*/*/(SessionQueueAbandonTests*)/*` | SessionQueueAbandonTests | 0 failed | 1 | 6 | true | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut-antiphon-server-persistence-tests/ | cut-15 | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | AppDbContextModelTests, SessionTranscriptSummaryMigrationInvariantTests | 0 failed | 1 | 6 | true | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut-antiphon-server-phonehome-tests/ | cut-16 | `/*/*/(PhoneHomeOutageMentionTests*)/*` | PhoneHomeOutageMentionTests | 0 failed | 1 | 5 | true | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut-antiphon-server-receiptscan-tests/ | cut-17 | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | Receipt scan and notification destinations | 0 failed | 1 | 5 | true | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut-antiphon-server-sessionqueue-tests/ | cut-18 | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | SessionMessageQueuePhoneHomeDropTests | 0 failed | 1 | 5 | true | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut-antiphon-sessionrunner-tests/ | cut-19 | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | C1677TempFamilyRegistryTests, ProcessSpawnLimitTests | 0 failed | 1 | 1 | true | n/a |
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-20 | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(DelegationTestServicesTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | Fixed and impacted main classes | 0 failed | 41 | 8 | true | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-21 | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | Land notifications and receipts | 0 failed | 32 | 2 | true | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-22 | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | Land notifications and receipts | 0 failed | 104 | 6 | true | n/a |
| CP-merge-subset-tests-land-3 | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-23 | `/*/*/(AgentTaskLandReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | Land notifications and receipts | 0 failed | 1 | 3 | true | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut-antiphon-tests-checkpoints/ | cut-24 | `/*/*/(CheckpointReceiptSafetyTests*)/*` | CheckpointReceiptSafetyTests | 0 failed | 10 | 4 | true | n/a |
| CP-merge-subset-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-25 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | DelegationDispatchRecoveryBoundaryTests | 0 failed | 1 | 2 | true | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut-antiphon-tests/ | cut-26 | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | Linux policy and skip roster | 0 failed | 2 | 2 | true | n/a |
