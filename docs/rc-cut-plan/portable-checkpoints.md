# Portable checkpoints for rc/2026-12-23

Run this plan on server2 Linux at **2a799bef58352d3980296b25bbca85f85482a80f**. The base for the diff is the superseded rc/2026-12-22 pin `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`. Run 23091e6c supplies no passes. Keep HEAD at the tested pin. Read the plan as data from the task branch.

The pinned `--merge-subset` selector returned 25 portable rows in 16 projects, including 11 repository invariant rows, and **zero Windows rows**. Use each ID once. No migration row applies. The main invariant row already covers `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder`. Confirm that case by identity in the discovery and TRX.

## Changes covered by the new selection

The separate `--release-uncapped` Impact selection covers 573 changed paths and 852 entries. Its one Windows filter belongs to subsequent qualification. The new skip roster invalidates the earlier Impact baseline. The Windows task `a1e25d6e` retains both original selectors from task `edd78f10` under `.antiphon/cut/`.

| Change in the pinned range | Where to check coverage |
|---|---|
| CARD-2673 Git long paths, `fe40bc3a5` | The fix is an ancestor of the pin. Impact selects `RepoCommandExecutorTests`. |
| C599 `ReleaseGateFixture` and `FailedFirstArmCases` ledger windows, `23f68e6b1` and `cedea4b17` | Impact selects `ReleaseGateRunTests` and `RcFailedFirstExecutionTests`, including the authority fixture. |
| C2607 and C487 fixture isolation under `ANTIPHON_RC_BUILD_MODE=selected`, `1b337fe0d` and `bfd54da4c` | Impact selects `C2607ImpactReleaseTests` and `NightlyTestsParityTests`. The build mode is for the later Windows supervisor. |
| Hosting fixture `AbandonWebAppFactory`, `ade88cbf7`, and nested fixture census, `bded24380` with `298165ac2` | The hosting row selects `SessionQueueAbandonTests`. The main invariant row includes `TestLaneCategoryGuardTests`. |
| CARD-2676 runner child isolation, `ec5683959` | Impact selects `RunnerChildIsolationTests` and `RunnerStartupReadinessTests`. Keep all test runners isolated from production. |
| Windows roster correction, `2a799bef5` | The A5 platform checks run in the cut. Impact selects the whole `CheckpointSourceStateTests` class via `skip-roster`. Only Windows has the new roster allowance for `untracked_non_utf8_name_is_never_read`. It must run on Linux when selected. |

The canonical 68-entry skip roster digest is `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`.

## Prepare the run

Read [cut receipts](../orchestration-loop.md#rc-cut-receipts), [checkpoints and slots](../testing-and-build.md#checkpoint-runner-tool-card-0723) and [release gates](../release-gates.md). Start in the assigned Linux worktree at the pin. Set `plan_sha` to the full plan commit in the dispatch. Read the plan with `git show`, leaving HEAD and tracked files unchanged. Keep the plan copy, manifest and evidence inside the worktree. The Node check compares this table with the digest of the saved selector's ordered ID, project and exact filter triples. Use that selection without regenerating it.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
export pin=2a799bef58352d3980296b25bbca85f85482a80f
base=48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff
cd "$(git rev-parse --show-toplevel)"
test "$(uname -s)" = Linux
test "$(git rev-parse HEAD)" = "$pin"
git diff --quiet HEAD --
git merge-base --is-ancestor "$base" "$pin"
git ls-files -v | awk '/^[a-zS]/{bad=1} END{exit bad}'
test -n "$plan_sha"
git fetch origin refs/heads/feat/card-task-a1e25d6e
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
  '71ea88928e12cb91fe77f81e38080494b03ac9e464f984963202c7cf55d71440')
fs.writeFileSync(dir+'/rows.tsv',rows)
fs.writeFileSync(dir+'/groups.tsv',Array.from(groups,([p,ids])=>p+'\t'+ids.join(',')+'\n').join(''))
NODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label rc-portable-import -- scripts/antiphon checkpoints import --plan "$ev/portable-checkpoints.md" --out "$manifest"
```

### Performance budget

Use the 16 project groups in `groups.tsv` once each, serially. The previous nine-row `Antiphon.Tests` group took 37m27s. This cut has eight rows in that group. Treat estimates as provisional. The 20-minute estimate for `CP-invariants-tests` imports as a 60-minute deadline. The warning above 45 minutes is advisory. Keep the runner's separate admission and execution limits. Report any group over 30 minutes with its membership, build time, slot wait, run ID, host and phase timings for the orchestrator's Debug follow-up. Record unavailable timings as unknown.

## Discovery and execution

1. Prepare fresh `client/dist` for E2E. Lease `npm --prefix client ci` if dependencies are missing and lease `npm --prefix client run build` separately. Use the normal isolated fixtures. Leave shared caches alone. Use native warm `bin/` and `obj/` with no alternate output paths. The table's build IDs identify receipts only.
2. Before running each invariant project, get its compiled discovery in the clean pinned worktree. Use separate leases for `dotnet build "$project" -nodeReuse:false --nologo` and `dotnet run --project "$project" --no-build -- --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$diag" --results-directory "$results"` with fresh, project-specific directories. Prefix each driver with `scripts/antiphon build-slot --label <label> --`. Retain assembly and diagnostic hashes. Read whole records, including multiline names, via `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery").Nodes` in the pinned CLI assembly. For each invariant filter select all nodes with category `RepositoryInvariant`. Save JSON with `sourceSha` and a `rows` array of `id`, `project`, `filter`, and the nonempty list of distinct expanded `uids`. Preserve original diagnostics privately.
3. For each line of `groups.tsv`, set `project` and `ids` from the two tab-separated fields. Keep the concurrency setting above for all launches. Run the following block once per project in the foreground, using one shared checkpoint build with analyzers. The runner leases its own slots. Finish validation before starting the next group.

```bash
test -n "$ids"
rc=0
log="$ev/$(basename "$project").log"
scripts/antiphon checkpoints run "$manifest" --rows "$ids" --strict-source --analyzers --expected-source-sha "$pin" --max-wait 570s 2>&1 | tee "$log" || rc=$?
run=$(awk '$1=="RUN" && $3=="started"{print $2;exit}' "$log")
while [ "$rc" = 75 ]; do
  test -n "$run"
  rc=0
  scripts/antiphon checkpoints wait "$run" --expected-source-sha "$pin" --max-wait 570s 2>&1 | tee -a "$log" || rc=$?
done
if [ "$rc" != 0 ]; then exit "$rc"; fi
test -n "$run"
```

4. After each successful run, keep the original `.antiphon/checkpoints/<run>/report.json`, `report.md`, logs and `rows/<id>/run.trx`. Copy each receipt and its row TRX files with the same layout into a private transfer pack. For every ID use `scripts/antiphon checkpoints validate --evidence "$report" --expected-source-sha "$pin" --rows "$id"` on the original and then on the copy with `--verify-pack`. For invariant rows append `--required-invariant-cases "$inventory"` to **both** while the original paths exist. Require strict, clean source at the pin on the report, row and build, verified build provenance, the exact filters, floors, and all invariant UIDs. Account for any admitted platform skips individually with test ID and reason.
5. Stop at the first failure or refusal, including a build-slot timeout, a stale output tree exceeding the 10,000-file ceiling or a hard-linked npm esbuild cache. Preserve the exact command, message, exit, run ID, timings, evidence and uncovered IDs. A failed report credits no siblings. Leave tests, guards, shared caches and receipts intact. A one-row recovery in a fresh checkout requires separate authorization. The orchestrator handles any cold reset before whole qualification. Its 300-second transport timeout alone does not indicate a test failure.
6. Retain an index covering all 25 rows, including counts, missing UIDs, startup, row and project wall seconds, paths, hashes and both validator results. Preserve the original Linux paths and unedited CHECKPOINT lines. Guard each receipt pack with `scripts/antiphon checkpoints guard-evidence --evidence "$pack"`. Include the plan, `rows.tsv`, `groups.tsv`, manifest, inventory, validation logs and checksums with the packs. Return the archive path, size and SHA-256 plus the index and evidence paths. Keep secrets and caches out of the archive.

## Verification design

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-a1e2-l-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-a1e2-l-antiphon-e2e/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-a1e2-l-antiphon-gitinprocess-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 3 | 12 | true | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-a1e2-l-antiphon-markdownpdf-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-a1e2-l-antiphon-messaging-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-a1e2-l-antiphon-ptyhost-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-a1e2-l-antiphon-resilience-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-a1e2-l-antiphon-server-git-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-a1e2-l-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-a1e2-l-antiphon-tests-invariants/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 12 | true | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/*/*[Category=RepositoryInvariant]` | Repository invariants | 0 failed | 1 | 20 | true | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-a1e2-l-antiphon-agents-pty-tests/ | merge-high-radius | `/*/*/(ProcessSpawnLimitTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-a1e2-l-antiphon-e2e/ | merge-high-radius | `/*/*/(ContractSnapshotTests*)/*` | Portable cut selection | 0 failed | 5 | 10 | true | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-a1e2-l-antiphon-server-hosting-tests/ | merge-high-radius | `/*/*/(SessionQueueAbandonTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-a1e2-l-antiphon-server-persistence-tests/ | merge-high-radius | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-a1e2-l-antiphon-server-phonehome-tests/ | merge-high-radius | `/*/*/(PhoneHomeOutageMentionTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-a1e2-l-antiphon-server-sessionqueue-tests/ | merge-high-radius | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-a1e2-l-antiphon-sessionrunner-tests/ | merge-high-radius | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(DelegationTestServicesTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | Portable cut selection | 0 failed | 41 | 15 | true | n/a |
| CP-merge-subset-tests-land-1 | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | Portable cut selection | 0 failed | 32 | 5 | true | n/a |
| CP-merge-subset-tests-land-2 | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | Portable cut selection | 0 failed | 104 | 10 | true | n/a |
| CP-merge-subset-tests-land-3 | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/(AgentTaskLandReceiptTests*)\|(LandReceiptScanCacheTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-a1e2-l-antiphon-tests-checkpoints/ | merge-high-radius | `/*/*/(CheckpointReceiptSafetyTests*)/*` | Portable cut selection | 0 failed | 10 | 3 | true | n/a |
| CP-merge-subset-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | Portable cut selection | 0 failed | 1 | 12 | true | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-a1e2-l-antiphon-tests/ | merge-high-radius | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | Portable cut selection | 0 failed | 2 | 3 | true | n/a |
