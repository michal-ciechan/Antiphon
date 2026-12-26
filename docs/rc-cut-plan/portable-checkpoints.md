# Portable checkpoints for rc/2026-12-26

Run on native server2 Linux at `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. The plan commit is for handoff only. Keep HEAD pinned and use fresh proof throughout. Outside changes to this worktree or its evidence are unsupported and can invalidate the result.

## What changed since the fourth pin

This is the fifth pin of rc/2026-12-26. The fourth pin's plan is branch `feat/card-task-79046c0d-plan` at `6b6cf15dcf2f77b81d44ac6e71b83680ac5ea974` (plan commit `b35e0ef67d79e459a996b3fd40bccd831cb5bcd0`, pin `c8862401a555ea17eae2c6c30fd6cdfaec5d0d41`, 111 rows: main 38, other 73). This pin `746d22b4e9ce137f221df0728e0d6b0e5e4abde9` is that pin plus three lines in `tests/Antiphon.Tests/Application/C0824WorkspaceSlotServerTests.cs`: the Linux holder assertion now requires `/proc/<pid>/stat` field 22 (start ticks) beside PID, argv0 and kind. No new `[Test]` method. Every fourth-pin row is kept, including `CP-cut-C0824WorkspaceSlotServerTests` at floor 18. The merge subset was regenerated for `de5b80e9ff731394c948eeeda396e0285486cf7e..746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. No previous digest was copied. The recomputed selector digest `c318d305186150fb1c6b47c8f48b75d33241d81e52d605cc16f24bd60c218cd0`, the 70-entry skip digest `77dcc88b87a3890db84f51143f3bbe1af71a895fcb732665874993c569a2a8ad` and the execution-order digest `006fb4559548e5396aa6a94f5c78513cfc5f62ebfea2aa3e7937b83bbffd7148` match the fourth pin plan because the 39 selector rows, their filters, the skip roster and the 111 execution rows are unchanged.


## Linux floor correction for the two message-queue pty rows

`CP-cut-SessionMessageQueueGrokPtyIntegrationTests` minimum changes from 6 to 1. `CP-cut-SessionMessageQueuePtyIntegrationTests` minimum changes from 8 to 1. Linux executes one case in each class. The other cases are Windows-only ConPTY skips (5 and 8). The Windows cut of task f131693b ran both classes at 6/6 and 9/9. The earlier floors counted those Windows cases, so the Linux rows ended roster-miss with exit 3 and no failing assertion.


## What changed since attempt 19

This is the fourth pin of rc/2026-12-26. The previous Linux cut is task 345cf312: plan tip `1679f121310de4331707bd8313708ea4935319c6`, plan commit `af39e25f3ef72cea7822ca41ee27b6d154fdd472`, pin `ee1243de4de533f9b85e835eddd2cfd1ba561cd1`, 92 rows, 4,252 passed, 0 failed, 8 Windows-only skips. This pin `c8862401a555ea17eae2c6c30fd6cdfaec5d0d41` is that pin plus test repairs only: 21 C# files under `tests/` and regenerated `tests/derived-impact-index.json`. No product code, no project file and no policy file. The merge subset was regenerated for `de5b80e9ff731394c948eeeda396e0285486cf7e..c8862401a555ea17eae2c6c30fd6cdfaec5d0d41`. No previous digest was copied. The recomputed selector digest `c318d305186150fb1c6b47c8f48b75d33241d81e52d605cc16f24bd60c218cd0` and the 70-entry skip digest `77dcc88b87a3890db84f51143f3bbe1af71a895fcb732665874993c569a2a8ad` match the previous plan because the 39 selector rows, their filters and the skip roster are unchanged. The execution-order digest is `006fb4559548e5396aa6a94f5c78513cfc5f62ebfea2aa3e7937b83bbffd7148` because 19 whole-class rows were added.

`CheckpointReceiptSafetyTests` changed and remains inside `CP-merge-subset-antiphon.tests.checkpoints`, which already holds that class whole, so it gets no extra row. Its `[Test]` count is still 8 and the floor stays 10. `CheckpointBoundedProbe` is a helper, not a test class.

Whole-class rows added for every other changed test class, because each runs at least one case on Linux and neither the selector nor the kept rows hold it:

- `tests/Antiphon.Tests`: `AgentTaskServiceIntegrationTests` (88), `AgentSessionCancelledTurnTests` (20), `C0824WorkspaceSlotServerTests` (18), `ExpectationDirectDeliveryTests` (14), `TranscriptPromptSpanTests` (11), `ReleasePublishTests` (11), `RunSchedulerTests` (33), `SessionMessageQueueGrokPtyIntegrationTests` (6), `SessionMessageQueuePtyIntegrationTests` (8), `CheckpointSlotContractTests` (12), `CheckpointReadStallWitnessTests` (10), `PlanCoverageCommandTests` (10), `CheckpointAdmissionBudgetTests` (9), `TimeoutTests` (9), `TimingJournalTests` (7), `CheckpointAdmissionContractTests` (6), `CheckpointExecutorLogTests` (6), `CheckpointReceiptStallBudgetTests` (5).
- The two message-queue pty classes skip their ConPTY cases on Linux. `Spinner_fixture_keeps_the_ready_generation_when_the_first_submit_is_swallowed` and `A_submitted_marker_soft_wrapped_by_conpty_still_matches` run here.
- `tests/Antiphon.SessionRunner.Tests`: `C1818GcOwnerRobustnessTests` (10).

One hundred eleven rows: the 92 kept rows plus these 19. Main 38, other 73, 25 projects. Ten of the checkpoint classes compile into `tests/Antiphon.Tests.Checkpoints`, not `tests/Antiphon.Tests`. A strict run refuses to redirect them, so their rows name that project and sit in the other group. Floors for the new rows are the `[Test]` method counts. Argument cases can execute more.

This is the third pin of rc/2026-12-26. The previous Linux cut is task 3bef5c8b: plan tip `4f52f13c6c5b45711a0af3d340b0c85ac081513f`, plan commit `13de72b997742a3431759d2e8c42ee972990a2c9`, pin `820ab4d22736987caf092a441c03c3216dadfea4`, 92 rows, 4,259 tests, one red in `C2531HeldSyncDebtTests`. This pin `ee1243de4de533f9b85e835eddd2cfd1ba561cd1` differs from that pin in two files. `tests/Antiphon.Tests/Api/C2531HeldSyncDebtTests.cs` repairs that fault and adds `ObservedSettlementStillRefuses`. `tests/derived-impact-index.json` is regenerated for that test. The merge subset was regenerated for `de5b80e9ff731394c948eeeda396e0285486cf7e..ee1243de4de533f9b85e835eddd2cfd1ba561cd1`. No previous digest was copied. The recomputed selector digest `c318d305186150fb1c6b47c8f48b75d33241d81e52d605cc16f24bd60c218cd0`, the 70-entry skip digest `77dcc88b87a3890db84f51143f3bbe1af71a895fcb732665874993c569a2a8ad` and the execution-order digest `d724d8631e08700e14e6ab9172f196bb04dbb98ef039579efd6b429154b1f013` match that plan because the rows and filters are unchanged. `CP-cut-C2531HeldSyncDebtTests` minimum moves from 8 to 9 so the new case is required. Every other row is kept.

Attempt 19 is plan `4b8f3707c63b1c4d4ae0fbc6a26cb53f72ce3367` (63 rows: main 22, other 41) at pin `de5b80e9ff731394c948eeeda396e0285486cf7e`, branch tip `67d024bf2ed362017aed57c150ce111d1230a55d`. This pin is master `9fc3189887f1271d9a484d9287b045514295a55a` merged with that qualified head (339 commits, 627 files). Comparison base is `de5b80e9ff731394c948eeeda396e0285486cf7e`. The merge subset for that wider range is the selection regenerated above.

The selector now emits 39 portable rows and the same count of Windows rows (4). `migrations` is true. The persistence row is unchanged and stays `CP-merge-subset-antiphon.server.persistence.tests`. The migrations row gains `HostLoadPendingEventsMigrationTests`.

Selector changes:

- `CP-merge-subset-antiphon.server.taskprogress.tests` is gone. The kind no longer matches.
- `AgentTaskLandNotificationRecoveryTests`, `LandGraphEvaluationTests`, `LandRefusalDeliveryWitnessTests` and `LandingGitBatchingTests` sit in `CP-merge-subset-tests`. That is four land classes, so the selector no longer emits `CP-merge-subset-tests-land-1` or `CP-merge-subset-tests-land-2`.
- New invariant row `CP-invariants-antiphon.tests.assemblycensus`. Twelve namespace rows, not eleven.
- `DelegationDispatchRecoveryBoundaryTests` left the class bundle. The selector keeps only `C1149_C1150_Statement_budgets` as `CP-merge-subset-DelegationDispatchRecoveryBoundaryTests`. The whole class is `CP-cut-DelegationDispatchRecoveryBoundaryTests` so `C1153_Final_certificate_is_revalidated_under_lock` still runs.
- `AppHostRestartTests` left `CP-merge-subset-antiphon.tests.scripts`. That row is now `LiveLaneParityTests`, `LiveLaneProjectIsolationTests` and `LiveLaneStatusTests`. The whole class is `CP-cut-AppHostRestartTests`.
- `C0824WorkspaceSlotCustodyTests` left the session-runner bundle, which is now `C1677TempFamilyRegistryTests`, `ProcessSpawnLimitTests` and `RunnerCapabilitiesTests`. Custody changed in the range and is `CP-cut-C0824WorkspaceSlotCustodyTests`. Rehome and Reset stay.
- The pty row gains the five `LiveClaude*WiringTests` classes.
- The contracts row drops `CheckpointCleanSourceBuildContractTests`, `CheckpointColdBuildTests`, `CheckpointCrossShaParityTests`, `CheckpointRepeatBuildIsolationTests`, `CheckpointScriptedBuildFidelityTests` and `CheckpointTrackedBaselineBuildContractTests`.
- Expected-platform-skips grew from 69 entries to 70. Digest `77dcc88b87a3890db84f51143f3bbe1af71a895fcb732665874993c569a2a8ad`.

Every attempt 19 whole-class row is kept. Each of those classes still exists. A row is dropped only when its class is gone. None were.

Whole-class rows added because the commits since the base add or change a class in sessions, the message queue, landing, release tools or the session runner, and the selection does not already hold that class:

- Message queue: `DeliveryFailurePageTests`, `C2742RefundedTypingTests`, `C2742SwallowedEnterTests`, `C2742UnconfirmedTypingAlarmTests`, and the changed slow class `SessionMessageQueueDeliveryVerificationTests`.
- Sessions: `SessionStateWarmupTests`, `SessionStatePinQueryTests`, `SessionReconciliationExitEvidenceTests`, `SessionReconciliationPolicyTests`, and `AbsentLaunchPolicyTests` (named even though its file is unchanged at this pin; the selection does not hold it).
- Session runner: `ExitedTranscriptReleaseTests`, `ExitedSessionRetentionTests`, `AgentPinPublicationTests`, `C2541QuarantineAutoReleaseTests`, `C2627AbandonedSlotScanTests`, `C2682WarmRetentionTests`, `CandidateProbeRetentionTests`, `ClaudeDialogInputGuardTests`, `CodexSubscriptionUsageProbeTests`, `LinuxProcFileTests`.
- Landing, content changes only: `AgentTaskLandDispatchYieldTests`, `LandGeneratedArtifactTests`, `LandingProtocolHarnessTests`. Pure renames with no line changes were not added.
- Release tools: `QualificationHistoryTests`, `ReleaseTagAllocatorTests`, `RcProjectSelectionTests`, `ReleaseImpactRelationTests`.

`C0824WorkspaceSlotTimeoutBudgetTests` changed under `Invariants` and is already covered by `CP-invariants-sessionrunner`. `TestTimingOperationLabelTests` and `GitInProcessAssemblyTests` stay inside the selection, so they get no extra row.

Those additions, with the selector rows, were the third pin's ninety-two: 39 portable selector rows (including the four `CP-cut-companion-*` rows) and the kept whole-class rows. Main was 30 and other was 62 across 25 projects. This fourth pin keeps every one of those rows. `AbsentLaunchPolicyTests` has three methods and many `[Arguments]`; its floor stays 3.

## When to stop

- On an ordinary test failure, including a failing RepositoryInvariant test or a missing required UID, record it and let the current group finish, then run the other group too, so one attempt shows every failure. The cut is still RED if anything failed. Say so in the first line and certify nothing beyond what the tool certifies.
- Stop immediately only on a build failure, a refusal, a source mismatch, a missing host, an unleased operation, an invalid required proof or a hard-linked esbuild refusal. If an owned checkpoint is active, use `scripts/antiphon checkpoints stop "$run"` and await its terminal result.
- After both groups have ended, make exactly one recovery run for all outstanding rows of the failed projects. One red row voids the receipts of its whole project report ([rc cut receipts](../orchestration-loop.md#rc-cut-receipts), steps 2 and 3). Do not split that into several small recoveries. A second red is red. Never raise a timeout. List each failing test with its message and the load at the time. Exclude only a row that already has independent valid evidence at this pin. Do not rerun a project whose report validated.
- No source repair, cache or staging workaround, rc ref update, qualification launch, tag, publication or promotion. Push only the plan branch and, on failure, the evidence branch.

## Reproduce the selection

The [cut groups](../orchestration-loop.md#rc-cut-receipts) use all 39 portable rows from the merge subset. Windows owns the other four: `CP-merge-windows-tests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts-AnchoredPathDeleteWitnessTests`, `CP-merge-windows-antiphon.tests.checkpoints.contracts` and `CP-merge-windows-AgentTaskLandDeliveryE2ETests`. The four `CP-cut-companion-*` rows (CARD-2691) cover one `Antiphon.Tests` case each that Impact admission requires. They run on the main group's warm build and earn no Impact admission credit.

Attempt 19's extra rows are kept. The classes named in the previous section are this cut's additions. `TestTimingOperationLabelTests` gets no extra row because `CP-merge-subset-tests` still holds it whole. `GitInProcessAssemblyTests` is held whole by `CP-merge-subset-antiphon.gitinprocess.tests`. The gitinprocess invariant row is the namespace filter.

Use Bash at the worktree root. Set `plan_sha` to the caller's full plan SHA before the block: the plan commit on `feat/card-task-98b0a5f4-plan`. Its tree is the pin's tree plus this file. The branch tip above it is an empty commit whose message names the plan SHA, row counts and digests. Read that commit through Git without checking it out. Use Node for data scripts. Direct builds use native `bin/` and `obj/`. Checkpoint rows use the `bin-cut26-*` outputs in the table.

```bash
set -euo pipefail
export TUNIT_MAX_PARALLEL_TESTS=8
pin=746d22b4e9ce137f221df0728e0d6b0e5e4abde9
base=de5b80e9ff731394c948eeeda396e0285486cf7e
test "$(uname -s)" = Linux
test "$PWD" = "$(git rev-parse --show-toplevel)"
test "$(git rev-parse HEAD)" = "$pin"
git merge-base --is-ancestor "$base" "$pin"
git diff --quiet HEAD --
git ls-files -v | awk '/^[a-zS]/{bad=1} END {exit bad}'
git fetch origin refs/heads/feat/card-task-98b0a5f4-plan
git merge-base --is-ancestor "$plan_sha" FETCH_HEAD
test "$(git diff --name-only "$pin" "$plan_sha")" = docs/rc-cut-plan/portable-checkpoints.md
mkdir -p .antiphon
ev=$(mktemp -d "$PWD/.antiphon/cut26-linux-XXXXXXXX")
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
assert.equal(selection.windowsFilters.length, 4)
const {entries} = JSON.parse(fs.readFileSync('tests/expected-platform-skips.json'))
const roster = entries.map(e => [e.platform, e.test, e.reasonClass?.trim() || 'platform', e.reasonPrefix]
  .join('\n')).sort().join('\n')
assert.equal(entries.length, 70)
assert.equal(sha(roster), '77dcc88b87a3890db84f51143f3bbe1af71a895fcb732665874993c569a2a8ad')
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
assert.equal(selected.length, 39)
assert.equal(new Set(rows.map(r => r.id)).size, 111)
assert.equal(new Set(rows.map(r => r.project)).size, 25)
assert.equal(tsv(selected), tsv(selection.filters))
assert.equal(sha(tsv(selected)), 'c318d305186150fb1c6b47c8f48b75d33241d81e52d605cc16f24bd60c218cd0')
assert.equal(sha(tsv(rows)), '006fb4559548e5396aa6a94f5c78513cfc5f62ebfea2aa3e7937b83bbffd7148')
fs.writeFileSync(dir+'rows.tsv', tsv(selected))
fs.writeFileSync(dir+'manifest-rows.tsv', tsv(rows))
for (const [group,count] of [['main',38],['other',73]]) {
  const batch = rows.filter(r => r.group === group)
  assert.equal(batch.length, count)
  assert(batch.every((r,i) => !i || batch[i-1].minutes >= r.minutes))
  fs.writeFileSync(dir+group+'.ids', batch.map(r => r.id).join(',')+'\n')
}
console.log('Verified portable rows, execution order, two groups and expected skips')
ENDNODE
manifest="$ev/cut.yaml"
scripts/antiphon build-slot --label cut26-import -- scripts/antiphon checkpoints import \
  --plan "$ev/portable-checkpoints.md" --out "$manifest" > "$ev/import.log" 2>&1 < /dev/null
cat "$ev/import.log"
sha256sum "$manifest" | tee "$ev/manifest-sha256.txt"
```

Compare the imported IDs, project mappings, filters, minimums, estimates and nonserial settings with the table. The migration rule sets the main subset estimate to 60 minutes and produces a 180-minute timeout advisory. The main invariant estimate of 12 minutes is carried over from attempt 11, whose row took 286 s on Linux. Measure this cut independently. Covers numbers give original selector order. TSVs contain ID, project and unescaped filter separated by tabs, UTF-8 without BOM with LF after each row.

## Prepare each group

Run the thirty-eight main rows first. Start the other 73 as soon as the main run has ended, with no pause between the groups, whether it was green or had ordinary test failures. Prepare the second group's discovery while the first group runs. A second build in this worktree is not allowed, so finish any discovery build before the first group's build starts, one build at a time, and keep the discovered inventories ready. The second group's preparation (client build, Chromium, discovery builds) may be done before the first group, one build at a time. Keep the [checkpoint runner](../testing-and-build.md#checkpoint-runner-tool-card-0723) in this worktree with warm native `bin/` and `obj/` for direct builds, a single build at a time, separate slot leases for direct drivers and isolated test runners. Checkpoint rows use their table output and take their own slot. Capture wall times, slot grants and build logs. Keep all evidence inside the assigned worktree. Place scratch evidence under `$ev` and original runs in `.antiphon/checkpoints/`.

Before second-group discovery, prepare E2E. If Chromium is missing on the host, install it with the `playwright.ps1 install chromium` of the built E2E output, and report it. If dependencies are absent use `scripts/antiphon build-slot --label cut26-client-ci -- npm --prefix client ci`. Rebuild with `scripts/antiphon build-slot --label cut26-client-build -- npm --prefix client run build`.

Capture source-verified compiled TUnit discovery for each project with an invariant in the group and for Contracts in the second group. In the first group also capture discovery for `tests/Antiphon.Tests` and keep the complete case lists of `DelegationDispatchRecoveryBoundaryTests`, `C2531HeldSyncDebtTests`, `BootStallAttentionTests`, `TestTimingOperationLabelTests`, `RcFailedFirstPlannerTests`, `ReleaseCutTests`, `SourceRevisionStampContractTests`, `AntiphonCliLauncherTests`, `LandNonCodeSkipTests`, `StagedHelperBuildTests`, `BuildOutputNestingTests`, `C2607ImpactReleaseTests`, `RcImpactSelectedClassTests`, `ExpectedPlatformSkipRosterTests`, `PostLandEarlyWarningTests`, `SessionStateWarmupTests`, `SessionStatePinQueryTests`, `SessionReconciliationExitEvidenceTests`, `SessionReconciliationPolicyTests`, `QualificationHistoryTests`, `ReleaseTagAllocatorTests`, `LandGeneratedArtifactTests` and `LandingProtocolHarnessTests`, plus the four companion cases and the fourth-pin classes `AgentTaskServiceIntegrationTests`, `AgentSessionCancelledTurnTests`, `C0824WorkspaceSlotServerTests`, `ExpectationDirectDeliveryTests`, `TranscriptPromptSpanTests`, `ReleasePublishTests`, `RunSchedulerTests`, `SessionMessageQueueGrokPtyIntegrationTests`, `SessionMessageQueuePtyIntegrationTests`, `CheckpointSlotContractTests`, `CheckpointReadStallWitnessTests`, `PlanCoverageCommandTests`, `CheckpointAdmissionBudgetTests`, `TimeoutTests`, `TimingJournalTests`, `CheckpointAdmissionContractTests`, `CheckpointExecutorLogTests` and `CheckpointReceiptStallBudgetTests`. In the second group also keep the case lists of `AppHostRestartTests`, `DelegateWatchScriptTests`, `RcFailureHistoryTests`, `AntiphonAppFixtureHostPathTests`, `C0824WorkspaceSlotRehomeTests`, `C0824WorkspaceSlotResetTests`, `C0824WorkspaceSlotCustodyTests`, `GitInProcessAssemblyTests`, `AgentContextContractTests`, `QualificationRestartTests`, `DeliveryFailurePageTests`, `C2742RefundedTypingTests`, `C2742SwallowedEnterTests`, `C2742UnconfirmedTypingAlarmTests`, `SessionMessageQueueDeliveryVerificationTests`, `AbsentLaunchPolicyTests`, `ExitedTranscriptReleaseTests`, `ExitedSessionRetentionTests` and the other new `CP-cut-*` classes in that group, including `C1818GcOwnerRobustnessTests`, from discovery where the group captures it and otherwise from fresh TRX. A class with constructor arguments shows them in its type name. Set `project` to the corresponding table path for each invocation.

```bash
out="$ev/discovery/$(basename "$project")"
mkdir -p "$out/diag" "$out/results"
scripts/antiphon build-slot --label cut26-discovery-build -- dotnet build "$project" -nodeReuse:false --nologo \
  2>&1 | tee "$out/build.log"
if [[ "$project" == tests/Antiphon.Tests.Checkpoints.Contracts ]]; then
  host="$project/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll"
  if [[ ! -s "$host" ]]; then
    printf 'Missing or empty Contracts host after build %s\n' "$host" >&2
    exit 1
  fi
  sha256sum "$host" | tee "$out/host-sha256.txt"
fi
scripts/antiphon build-slot --label cut26-discovery-list -- dotnet run --project "$project" --no-build -- \
  --list-tests --no-progress --no-ansi --diagnostic --diagnostic-output-directory "$out/diag" \
  --results-directory "$out/results" 2>&1 | tee "$out/list.log"
```

The nonempty Contracts host must come from the build before the rows run. Preserve its path, hash and build log. Never stage it manually.

Use the pin's `Antiphon.Nightly.NightlyDiagnosticLog.Read(file, "discovery")` in `scripts/lib/Antiphon.Nightly/DiagnosticLog.cs` to read complete multiline records. Retain assembly and diagnostic hashes. For each of the 12 namespace rows, match `/*/*.Invariants/*/*` in its project, confirm the namespace ends in `.Invariants` and require the same membership as the `RepositoryInvariant` category. Reject duplicates, mismatches and empty selections. Set `inventory` to the group's JSON file with `sourceSha` and a `rows` array of `id`, `project`, `filter` and expanded `uids`. Separately retain the full discovered case lists named above and the required Contracts cases. `PostLandEarlyWarningTests` must discover 25 cases and `QualificationRestartTests` 51. If either count differs, stop before the groups and correct the plan minimum. Do not run a row whose floor cannot be met. A new row whose discovered count is below its floor gets the same correction before the groups run.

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

Require strict clean source, verified builds with analyzers, exact filters and floors, and every required UID in fresh TRX. Explain any admitted placement skip by identity, count and exact reason from the pin's `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs`. Keep that check separate from the 70-entry expected-platform-skips digest.

### Required passing results

- In `CP-cut-DelegationDispatchRecoveryBoundaryTests` explicitly report the **full** `DelegationDispatchRecoveryBoundaryTests` class by name with discovery and passing counts. Match every discovered case to a passing TRX result, zero skipped or missing. Name `C1153_Final_certificate_is_revalidated_under_lock(store-or-epoch-change)` separately. Include its `changed-generation` and `expired-proof` siblings. The selector method row covers only `C1149_C1150_Statement_budgets` and does not discharge the class.
- In `CP-cut-C2531HeldSyncDebtTests` report the **full** class with discovery and passing counts: all nine cases, zero skipped or missing, naming `InvalidRequest` and `ObservedSettlementStillRefuses` separately. The ninth case is the repair at this pin. Impact run 157dc39a failed the class, and the previous pin's Linux cut failed it again.
- In `CP-cut-BootStallAttentionTests` report the **full** class with discovery and passing counts: all seven cases, zero skipped or missing, naming `C1151_Attention_describes_detection_and_resolution(past-ceiling)` separately. Impact run 157dc39a failed it.
- Name `TestTimingOperationLabelTests.C1620_EveryCallSiteOperationLabelIsKept` as passing in `CP-merge-subset-tests`. The **full** class must pass. This cut gives it no separate row because the selection already holds it whole.
- In `CP-invariants-antiphon.tests.invariants` name `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` as passing.
- In `CP-merge-subset-antiphon.resilience.tests` report the **full** `ResilienceOptionsAndTelemetryTests` class with discovery and passing counts, zero skipped or missing, naming `Retry_terminal_and_circuit_signals_are_exported_once` separately.
- In `CP-cut-AppHostRestartTests` report the **full** `AppHostRestartTests` class with discovery and passing counts, zero missing, naming `An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once` separately. Attempt 13's second Linux run (task 3f2366b2) failed it on a clock tick; the pin contains the fix. The scripts subset no longer holds this class.
- In `CP-invariants-antiphon.gitinprocess.tests` require the namespace proof, and in `CP-merge-subset-antiphon.gitinprocess.tests` report the **full** `GitInProcessAssemblyTests` class (three cases) with discovery and passing counts, naming `Mirror_holds_the_gitinprocess_tests` separately. It was attempt 14's only failure (task 4ac5b3dd).
- In `CP-cut-C0824WorkspaceSlotRehomeTests`, `CP-cut-C0824WorkspaceSlotResetTests` and `CP-cut-C0824WorkspaceSlotCustodyTests` report the **full** classes with discovery and passing counts, zero skipped or missing. Rehome and Reset are `[NativeLinuxOnly]`. This is their only proof at this pin.
- Report each extra `CP-cut-*` whole-class row with discovery and passing counts, zero failed or missing. That includes the attempt 19 rows and this cut's additions: the message-queue classes, the session classes, the session-runner classes, the three landing classes, and the four release-tool classes. Give each skip by name with its reason.
- Report each fourth-pin `CP-cut-*` row the same way. Name `Spinner_fixture_keeps_the_ready_generation_when_the_first_submit_is_swallowed` and `A_submitted_marker_soft_wrapped_by_conpty_still_matches` as the Linux cases of the two pty classes. Name every ConPTY skip with the reason `ConPTY only on Windows` or `CARD-0778 CP-3 requires Windows modern ConPTY`.
- In the four `CP-cut-companion-*` rows require one executed and passed case each, zero skipped: `C2368_CheckpointOutputReleasesAndReusesSlot`, `C2368_ReferenceFolderIsATrackedLinuxDefault`, `C2368_TrackedReferenceFolderReachesSdk` and `C495_VersionAdvertisesLandV2`. They grant no Impact admission credit.
- In `CP-invariants-tests` require all six `PlanCheckpointClassSelectionGuardTests` cases, specifically `C2082_Repository_readers_belong_to_the_invariant_namespace`. Require `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with its limit of 15,000. Report the count if emitted. Label any independent file count separately.
- In that invariant row require `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`, `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` and both `TestLaneCategoryGuardTests` cases `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text`.
- For Contracts require all three `CheckpointBoundedReaderTests` cases including both FIFO variants and `C1381_Project_read_budget_excludes_startup_delay`, plus `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` and `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts`.
- Name `C1385_RegistryMatchesNarrowGraph` with its elapsed time against its 45 s and 77 s limits. Name `CP-merge-subset-antiphon.migrations.tests` and `CheckpointTempLifecycleTests.setup_failure_runs_teardown`, which both failed under load in task 780d3525 and passed alone.

### Evidence and reporting

Report all 111 IDs with project, lane, run ID, report path, validation, executed/passed/failed/skipped counts, missing UIDs and row wall seconds. Give group startup and wall times, builds and slot waits. Flag any group over 30 minutes. Compare with earlier Linux groups: main 826.5 s with 18 rows and other 603.7 s with 35 rows (attempt 14, task 4ac5b3dd). Record the one-minute load average every minute while rows run. Report minimum, maximum and median per group.

On failure, separate failed, interrupted, unexecuted and unproven green rows. A failed report certifies no rows. For a failed multi-project group use the original independent project reports for any valid proof, with the same checks. The one recovery run for every outstanding row of the failed projects is the only rerun.

Preserve each failure in the final report itself before releasing the workspace. Copy the failing row's console, TRX and reports into the full task report, or push them to `feat/card-task-98b0a5f4-evidence` and give its name and full SHA. Include verbatim failure output, the failing TRX records with stacks and counters, and the associated group and project report entries. Include run IDs, exact paths, SHA-256 checksums and unedited CHECKPOINT and CHECKPOINT-TIMING lines. State which artifacts were never emitted. Omit secrets and identify any necessary redactions. Keep generated files out of the task branch. Leave raw `.diag` logs over 25 MiB out of the archive. The evidence guard refuses some file names, so use `.txt` or `.xml.txt` names in the archive copy.

Preserve selector output, manifests, original reports, console logs, TRX, discovery inventories, checksums and timing lines. Keep raw diagnostics and TSVs under `$ev`. Include TSV text as `.txt` in the transfer directory under the [evidence pack rules](../testing-and-build.md#evidence-pack-content-card-2126). Index and guard it with `scripts/antiphon checkpoints guard-evidence --evidence "$transfer"` before archiving. Return archive path, size, SHA-256 and index path. Copy those three into the report's first lines.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(C1514TaskLoadWindowTests*)\|(Card1277PtyHostFixtureTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationTestServicesTests*)\|(ExpectationDebtTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ImpactedClassesSelectorTests*)\|(LandGraphEvaluationTests*)\|(LandRefusalDeliveryWitnessTests*)\|(LandingGitBatchingTests*)\|(LiveLaneEvidenceTests*)\|(LiveLaneExecutableTests*)\|(LiveLaneFingerprintTests*)\|(LiveLaneInventoryTests*)\|(LiveLaneIsolationTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(PhoneHomeRollingRunnerTests*)\|(PreDispatchFailureDeliveryTests*)\|(ProcessSpawnLimitTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(RefOnlyProductionCompositionTests*)\|(RepoToplevelFidelityTests*)\|(RunnerDefaultMigrationTests*)\|(ServerGitProcessTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestDbFixtureLifecycleTests*)\|(TestSelectionTests*)\|(TestTimingOperationLabelTests*)\|(UnmarkedWaitingContractTests*)/*` | 30 merge subset | 0 failed | 41 | 60 | false | n/a |
| CP-cut-AgentTaskServiceIntegrationTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/AgentTaskServiceIntegrationTests/*` | Fourth pin test repair | 0 failed | 88 | 20 | false | n/a |
| CP-cut-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/DelegationDispatchRecoveryBoundaryTests/*` | Whole class; selector keeps the statement-budget method | 0 failed | 70 | 15 | false | n/a |
| CP-invariants-tests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*.Invariants/*/*` | 12 RepositoryInvariant | 0 failed | 1 | 12 | false | n/a |
| CP-cut-ReleaseTagAllocatorTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ReleaseTagAllocatorTests/*` | Commits since de5b80e9 | 0 failed | 8 | 10 | false | n/a |
| CP-cut-SessionStateWarmupTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionStateWarmupTests/*` | Commits since de5b80e9 | 0 failed | 26 | 10 | false | n/a |
| CP-cut-AgentSessionCancelledTurnTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/AgentSessionCancelledTurnTests/*` | Fourth pin test repair | 0 failed | 20 | 10 | false | n/a |
| CP-cut-PostLandEarlyWarningTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/PostLandEarlyWarningTests/*` | Commits since ac430b21 | 0 failed | 25 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotServerTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C0824WorkspaceSlotServerTests/*` | Fourth pin test repair | 0 failed | 18 | 8 | false | n/a |
| CP-cut-ReleasePublishTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ReleasePublishTests/*` | Fourth pin test repair | 0 failed | 11 | 8 | false | n/a |
| CP-cut-AntiphonCliLauncherTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/AntiphonCliLauncherTests/*` | Impact 0c6601c5 failure fix | 0 failed | 42 | 5 | false | n/a |
| CP-cut-C2531HeldSyncDebtTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C2531HeldSyncDebtTests/*` | Impact 157dc39a failure fix | 0 failed | 9 | 5 | false | n/a |
| CP-cut-C2607ImpactReleaseTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C2607ImpactReleaseTests/*` | Commits since 5e425c31 | 0 failed | 6 | 5 | false | n/a |
| CP-cut-LandGeneratedArtifactTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/LandGeneratedArtifactTests/*` | Commits since de5b80e9 | 0 failed | 17 | 5 | false | n/a |
| CP-cut-LandingProtocolHarnessTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/LandingProtocolHarnessTests/*` | Commits since de5b80e9 | 0 failed | 9 | 5 | false | n/a |
| CP-cut-LandNonCodeSkipTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/LandNonCodeSkipTests/*` | Brief extra | 0 failed | 69 | 5 | false | n/a |
| CP-cut-ExpectationDirectDeliveryTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ExpectationDirectDeliveryTests/*` | Fourth pin test repair | 0 failed | 14 | 5 | false | n/a |
| CP-cut-TranscriptPromptSpanTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/TranscriptPromptSpanTests/*` | Fourth pin test repair | 0 failed | 11 | 5 | false | n/a |
| CP-cut-SessionMessageQueueGrokPtyIntegrationTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionMessageQueueGrokPtyIntegrationTests/*` | Fourth pin test repair | 0 failed | 1 | 5 | false | n/a |
| CP-cut-BootStallAttentionTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/BootStallAttentionTests/*` | Impact 157dc39a failure fix | 0 failed | 7 | 3 | false | n/a |
| CP-cut-BuildOutputNestingTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/BuildOutputNestingTests/*` | Brief extra | 0 failed | 8 | 3 | false | n/a |
| CP-cut-companion-C2368_CheckpointOutputReleasesAndReusesSlot | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 36 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_ReferenceFolderIsATrackedLinuxDefault | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 37 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C2368_TrackedReferenceFolderReachesSdk | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 38 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-companion-C495_VersionAdvertisesLandV2 | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 39 CARD-2368 companion | 0 failed | 1 | 3 | false | n/a |
| CP-cut-ExpectedPlatformSkipRosterTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ExpectedPlatformSkipRosterTests/*` | Commits since 5e425c31 | 0 failed | 3 | 3 | false | n/a |
| CP-cut-QualificationHistoryTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/QualificationHistoryTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-RcFailedFirstPlannerTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/RcFailedFirstPlannerTests/*` | Impact 0c6601c5 failure fix | 0 failed | 2 | 3 | false | n/a |
| CP-cut-RcImpactSelectedClassTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/RcImpactSelectedClassTests/*` | Commits since 5e425c31 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-ReleaseCutTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ReleaseCutTests/*` | Impact 0c6601c5 failure fix | 0 failed | 9 | 3 | false | n/a |
| CP-cut-SessionReconciliationExitEvidenceTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionReconciliationExitEvidenceTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-SessionReconciliationPolicyTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionReconciliationPolicyTests/*` | Commits since de5b80e9 | 0 failed | 3 | 3 | false | n/a |
| CP-cut-SessionStatePinQueryTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionStatePinQueryTests/*` | Commits since de5b80e9 | 0 failed | 5 | 3 | false | n/a |
| CP-cut-SourceRevisionStampContractTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SourceRevisionStampContractTests/*` | Impact 0c6601c5 failure fix | 0 failed | 11 | 3 | false | n/a |
| CP-cut-StagedHelperBuildTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/StagedHelperBuildTests/*` | Brief extra | 0 failed | 3 | 3 | false | n/a |
| CP-merge-subset-DelegationDispatchRecoveryBoundaryTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | 34 merge subset | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | 35 merge subset | 0 failed | 2 | 3 | false | n/a |
| CP-cut-SessionMessageQueuePtyIntegrationTests | cut | tests/Antiphon.Tests -> bin-cut26-antiphon-tests/ | main | `/*/*/SessionMessageQueuePtyIntegrationTests/*` | Fourth pin test repair | 0 failed | 1 | 3 | false | n/a |
| CP-cut-SessionMessageQueueDeliveryVerificationTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/SessionMessageQueueDeliveryVerificationTests/*` | Commits since de5b80e9 | 0 failed | 122 | 30 | false | n/a |
| CP-merge-subset-antiphon.migrations.tests | cut | tests/Antiphon.Migrations.Tests -> bin-cut26-antiphon-migrations-tests/ | other | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | 17 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.server.persistence.tests | cut | tests/Antiphon.Server.Persistence.Tests -> bin-cut26-antiphon-server-persistence-tests/ | other | `/*/*/(AppDbContextModelTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | 25 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints.contracts | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut26-antiphon-tests-checkpoints-contracts/ | other | `/*/*/(AnchoredPathDeleteWitnessTests*)\|(C1981LeaseTempDriverTests*)\|(CheckpointAdmissionGitContractTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointHeldHandleTests*)\|(CheckpointLargeStampTests*)\|(CheckpointOwnedOutputTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointSourceStateTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointWindowsReadModeTests*)\|(DetachedLauncherTests*)\|(EvidenceFolderGitContractTests*)\|(OutputCleanupContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(SafeDeleteTrackedPathDifferentialTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(UnsafeDeleteRecoveryTests*)/*` | 32 merge subset | 0 failed | 1 | 10 | false | n/a |
| CP-merge-subset-e2e | cut | tests/Antiphon.E2E -> bin-cut26-antiphon-e2e/ | other | `/*/*/(ContractSnapshotTests*)/*` | 14 merge subset | 0 failed | 5 | 10 | false | n/a |
| CP-cut-AbsentLaunchPolicyTests | cut | tests/Antiphon.Server.Boot.Tests -> bin-cut26-antiphon-server-boot-tests/ | other | `/*/*/AbsentLaunchPolicyTests/*` | Commits since de5b80e9 | 0 failed | 3 | 8 | false | n/a |
| CP-cut-AppHostRestartTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/AppHostRestartTests/*` | Left the scripts subset | 0 failed | 32 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotCustodyTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotCustodyTests/*` | Left the sessionrunner subset | 0 failed | 44 | 8 | false | n/a |
| CP-cut-C0824WorkspaceSlotResetTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotResetTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 45 | 8 | false | n/a |
| CP-cut-CodexSubscriptionUsageProbeTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/CodexSubscriptionUsageProbeTests/*` | Commits since de5b80e9 | 0 failed | 22 | 8 | false | n/a |
| CP-cut-QualificationRestartTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/QualificationRestartTests/*` | Commits since ac430b21 | 0 failed | 51 | 8 | false | n/a |
| CP-invariants-antiphon.tests.invariants | cut | tests/Antiphon.Tests.Invariants -> bin-cut26-antiphon-tests-invariants/ | other | `/*/*.Invariants/*/*` | 11 RepositoryInvariant | 0 failed | 1 | 8 | false | n/a |
| CP-cut-C1818GcOwnerRobustnessTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C1818GcOwnerRobustnessTests/*` | Fourth pin test repair | 0 failed | 10 | 8 | false | n/a |
| CP-merge-subset-antiphon.server.hosting.tests | cut | tests/Antiphon.Server.Hosting.Tests -> bin-cut26-antiphon-server-hosting-tests/ | other | `/*/*/(SessionQueueAbandonTests*)/*` | 21 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.phonehome.tests | cut | tests/Antiphon.Server.PhoneHome.Tests -> bin-cut26-antiphon-server-phonehome-tests/ | other | `/*/*/(PhoneHomeOutageMentionTests*)/*` | 26 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-merge-subset-antiphon.server.sessionqueue.tests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | 28 merge subset | 0 failed | 1 | 6 | false | n/a |
| CP-cut-AgentPinPublicationTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/AgentPinPublicationTests/*` | Commits since de5b80e9 | 0 failed | 8 | 5 | false | n/a |
| CP-cut-AgentTaskLandDispatchYieldTests | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut26-antiphon-server-landdelivery-tests/ | other | `/*/*/AgentTaskLandDispatchYieldTests/*` | Commits since de5b80e9 | 0 failed | 6 | 5 | false | n/a |
| CP-cut-C0824WorkspaceSlotRehomeTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C0824WorkspaceSlotRehomeTests/*` | Brief extra; NativeLinuxOnly | 0 failed | 21 | 5 | false | n/a |
| CP-cut-C2541QuarantineAutoReleaseTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C2541QuarantineAutoReleaseTests/*` | Commits since de5b80e9 | 0 failed | 14 | 5 | false | n/a |
| CP-cut-C2682WarmRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C2682WarmRetentionTests/*` | Commits since de5b80e9 | 0 failed | 12 | 5 | false | n/a |
| CP-cut-DelegateWatchScriptTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/DelegateWatchScriptTests/*` | Brief extra | 0 failed | 24 | 5 | false | n/a |
| CP-cut-DeliveryFailurePageTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/DeliveryFailurePageTests/*` | Commits since de5b80e9 | 0 failed | 15 | 5 | false | n/a |
| CP-cut-ExitedSessionRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/ExitedSessionRetentionTests/*` | Commits since de5b80e9 | 0 failed | 10 | 5 | false | n/a |
| CP-cut-ExitedTranscriptReleaseTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/ExitedTranscriptReleaseTests/*` | Commits since de5b80e9 | 0 failed | 7 | 5 | false | n/a |
| CP-cut-SettingOverridesApiTests | cut | tests/Antiphon.Server.ApiSettings.Tests -> bin-cut26-antiphon-server-apisettings-tests/ | other | `/*/*/SettingOverridesApiTests/*` | Commits since 6b8fcd0f | 0 failed | 15 | 5 | false | n/a |
| CP-merge-subset-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut26-antiphon-agents-pty-tests/ | other | `/*/*/(LiveClaudeDeliveryWiringTests*)\|(LiveClaudeEvidenceWiringTests*)\|(LiveClaudeExecutableWiringTests*)\|(LiveClaudeIsolationWiringTests*)\|(LiveClaudeStartupWiringTests*)\|(ProcessSpawnLimitTests*)/*` | 13 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut26-antiphon-gitinprocess-tests/ | other | `/*/*/(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | 15 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut26-antiphon-resilience-tests/ | other | `/*/*/(DatabaseReadResilienceTests*)\|(HttpReadResilienceTests*)\|(HttpResilienceRegistrationTests*)\|(ResilienceBudgetTests*)\|(ResilienceCircuitTests*)\|(ResilienceOptionsAndTelemetryTests*)\|(ResiliencePredicateTests*)/*` | 18 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.agenttui.tests | cut | tests/Antiphon.Server.AgentTui.Tests -> bin-cut26-antiphon-server-agenttui-tests/ | other | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | 19 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut26-antiphon-server-git-tests/ | other | `/*/*/(GitIndexLockTests*)/*` | 20 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-1 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut26-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | 22 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-2 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut26-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | 23 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-3 | cut | tests/Antiphon.Server.LandDelivery.Tests -> bin-cut26-antiphon-server-landdelivery-tests/ | other | `/*/*/(AgentTaskLandReceiptTests*)/*` | 24 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | cut | tests/Antiphon.Server.ReceiptScan.Tests -> bin-cut26-antiphon-server-receiptscan-tests/ | other | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | 27 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-antiphon.tests.scripts | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/(LiveLaneParityTests*)\|(LiveLaneProjectIsolationTests*)\|(LiveLaneStatusTests*)/*` | 33 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut26-antiphon-messaging-tests/ | other | `/*/*/(InboxConversationMigrationTests*)/*` | 16 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-merge-subset-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)\|(RunnerCapabilitiesTests*)/*` | 29 merge subset | 0 failed | 1 | 5 | false | n/a |
| CP-cut-RunSchedulerTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/RunSchedulerTests/*` | Fourth pin test repair | 0 failed | 33 | 5 | false | n/a |
| CP-cut-AntiphonAppFixtureHostPathTests | cut | tests/Antiphon.E2E -> bin-cut26-antiphon-e2e/ | other | `/*/*/AntiphonAppFixtureHostPathTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2627AbandonedSlotScanTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/C2627AbandonedSlotScanTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742RefundedTypingTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742RefundedTypingTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742SwallowedEnterTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742SwallowedEnterTests/*` | Commits since de5b80e9 | 0 failed | 4 | 3 | false | n/a |
| CP-cut-C2742UnconfirmedTypingAlarmTests | cut | tests/Antiphon.Server.SessionQueue.Tests -> bin-cut26-antiphon-server-sessionqueue-tests/ | other | `/*/*/C2742UnconfirmedTypingAlarmTests/*` | Commits since de5b80e9 | 0 failed | 5 | 3 | false | n/a |
| CP-cut-CandidateProbeRetentionTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/CandidateProbeRetentionTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointContractDependencyTests | cut | tests/Antiphon.Tests.Checkpoints.Contracts -> bin-cut26-antiphon-tests-checkpoints-contracts/ | other | `/*/*/CheckpointContractDependencyTests/*` | Impact script host dependency | 0 failed | 1 | 3 | false | n/a |
| CP-cut-ClaudeDialogInputGuardTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/ClaudeDialogInputGuardTests/*` | Commits since de5b80e9 | 0 failed | 7 | 3 | false | n/a |
| CP-cut-LinuxProcFileTests | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*/LinuxProcFileTests/*` | Commits since de5b80e9 | 0 failed | 6 | 3 | false | n/a |
| CP-cut-RcFailureHistoryTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/RcFailureHistoryTests/*` | Impact 0c6601c5 failure fix | 0 failed | 4 | 3 | false | n/a |
| CP-cut-RcProjectSelectionTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/RcProjectSelectionTests/*` | Commits since de5b80e9 | 0 failed | 8 | 3 | false | n/a |
| CP-cut-ReleaseImpactRelationTests | cut | tests/Antiphon.Tests.Scripts -> bin-cut26-antiphon-tests-scripts/ | other | `/*/*/ReleaseImpactRelationTests/*` | Commits since de5b80e9 | 0 failed | 7 | 3 | false | n/a |
| CP-cut-SlackResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut26-antiphon-messaging-tests/ | other | `/*/*/SlackResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 14 | 3 | false | n/a |
| CP-cut-TelegramResilienceTests | cut | tests/Antiphon.Messaging.Tests -> bin-cut26-antiphon-messaging-tests/ | other | `/*/*/TelegramResilienceTests/*` | Commits since 6b8fcd0f | 0 failed | 8 | 3 | false | n/a |
| CP-invariants-antiphon.agents.pty.tests | cut | tests/Antiphon.Agents.Pty.Tests -> bin-cut26-antiphon-agents-pty-tests/ | other | `/*/*.Invariants/*/*` | 1 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.gitinprocess.tests | cut | tests/Antiphon.GitInProcess.Tests -> bin-cut26-antiphon-gitinprocess-tests/ | other | `/*/*.Invariants/*/*` | 3 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.markdownpdf.tests | cut | tests/Antiphon.MarkdownPdf.Tests -> bin-cut26-antiphon-markdownpdf-tests/ | other | `/*/*.Invariants/*/*` | 4 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.ptyhost.tests | cut | tests/Antiphon.PtyHost.Tests -> bin-cut26-antiphon-ptyhost-tests/ | other | `/*/*.Invariants/*/*` | 6 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.resilience.tests | cut | tests/Antiphon.Resilience.Tests -> bin-cut26-antiphon-resilience-tests/ | other | `/*/*.Invariants/*/*` | 7 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.server.git.tests | cut | tests/Antiphon.Server.Git.Tests -> bin-cut26-antiphon-server-git-tests/ | other | `/*/*.Invariants/*/*` | 8 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-antiphon.tests.assemblycensus | cut | tests/Antiphon.Tests.AssemblyCensus -> bin-cut26-antiphon-tests-assemblycensus/ | other | `/*/*.Invariants/*/*` | 10 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-e2e | cut | tests/Antiphon.E2E -> bin-cut26-antiphon-e2e/ | other | `/*/*.Invariants/*/*` | 2 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-messaging | cut | tests/Antiphon.Messaging.Tests -> bin-cut26-antiphon-messaging-tests/ | other | `/*/*.Invariants/*/*` | 5 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-invariants-sessionrunner | cut | tests/Antiphon.SessionRunner.Tests -> bin-cut26-antiphon-sessionrunner-tests/ | other | `/*/*.Invariants/*/*` | 9 RepositoryInvariant | 0 failed | 1 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/(CheckpointReceiptSafetyTests*)/*` | 31 merge subset | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointSlotContractTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointSlotContractTests/*` | Fourth pin test repair | 0 failed | 12 | 3 | false | n/a |
| CP-cut-CheckpointReadStallWitnessTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointReadStallWitnessTests/*` | Fourth pin test repair | 0 failed | 10 | 3 | false | n/a |
| CP-cut-PlanCoverageCommandTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/PlanCoverageCommandTests/*` | Fourth pin test repair | 0 failed | 10 | 3 | false | n/a |
| CP-cut-CheckpointAdmissionBudgetTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointAdmissionBudgetTests/*` | Fourth pin test repair | 0 failed | 9 | 3 | false | n/a |
| CP-cut-TimeoutTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/TimeoutTests/*` | Fourth pin test repair | 0 failed | 9 | 3 | false | n/a |
| CP-cut-TimingJournalTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/TimingJournalTests/*` | Fourth pin test repair | 0 failed | 7 | 3 | false | n/a |
| CP-cut-CheckpointAdmissionContractTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointAdmissionContractTests/*` | Fourth pin test repair | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointExecutorLogTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointExecutorLogTests/*` | Fourth pin test repair | 0 failed | 6 | 3 | false | n/a |
| CP-cut-CheckpointReceiptStallBudgetTests | cut | tests/Antiphon.Tests.Checkpoints -> bin-cut26-antiphon-tests-checkpoints/ | other | `/*/*/CheckpointReceiptStallBudgetTests/*` | Fourth pin test repair | 0 failed | 5 | 3 | false | n/a |
