# CARD-2301 · Restart planner can carry a failed chunk as passed

**Confirmed on `origin/master` `dc173a27f9022d51ac95846c06a72d5132aa2a0d`.** With an older passing root TRX and a newer failing TRX in a subdirectory, the compiled restart planner classified the only chunk as passed, carried it and selected zero chunks. The stopped-seed exporter supplied the old result because it reads one fixed path per suite and chunk. The same reader awarded pass credit when a newer launch timing record existed and the old pass was the only TRX. The Windows release directories were unavailable from server2. No production occurrence was established.

## How two attempts can share a directory

| Entry path | Directory and execution behavior |
|---|---|
| Normal Full or Impact dispatch | The prepared schedule checks that every suite/chunk key occurs exactly once. Execution visits that permutation once, skipping any invariant prefix already executed in this invocation. Impact narrows the schedule and uses the same executor. A failed chunk or watchdog timeout produces a result, with no retry loop. See [NightlyDispatch.cs:214](../../scripts/lib/Antiphon.Nightly/NightlyDispatch.cs#L214), [NightlyDispatch.cs:315](../../scripts/lib/Antiphon.Nightly/NightlyDispatch.cs#L315), [NightlyChunkRunner.cs:597](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L597), and [NightlyChunkRunner.cs:830](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L830). |
| New supervised run or Impact recut | The public starter refuses a task root with a supervisor identity and refuses a run ID named by the current state, lock or task-local copy. It starts one wrapper and waits for exit. The loop retries observations only. Normal `nightly-run --log-root` names a **parent**, and the non-incremental run directory is UTC minute plus the first eight characters of the run ID. A fresh run ID normally gives a fresh directory even under the same parent. An identical minute and eight-character prefix would collide if both launches were otherwise admitted, since creation accepts an existing directory. See [QualificationSupervisor.cs:519](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L519), [QualificationSupervisor.cs:665](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L665), [QualificationSupervisor.cs:733](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L733), [NightlyRun.cs:192](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L192), [NightlyRun.cs:515](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L515), and [NightlyRunParts.cs:133](../../scripts/lib/Antiphon.Nightly/NightlyRunParts.cs#L133). |
| Direct relaunch or manual replay | The lower-level `nightly-tests --log-root` is the **actual** evidence directory. It accepts an existing directory, and its unnamed default is minute-only. Repeating the invocation against the same root with a matching suite/chunk writes to the same top-level TRX target. A direct native replay can likewise target that file by choosing its results directory and filename, or leave a second TRX by targeting a subdirectory. The public option sets provide neither `--retry` nor a per-chunk rerun mode. The bound `--attempt` value accompanies the run without changing that TRX filename. Two direct invocations with a shared output directory have no log-root writer gate on this master. The normal wrapper instead has state and native qualification locks. These are code-established routes to shared output. I found no recorded operator replay into a previous qualification's evidence directory. See [NightlyTestsOptions.cs:17](../../scripts/lib/Antiphon.Nightly/NightlyTestsOptions.cs#L17), [NightlyRunOptions.cs:23](../../scripts/lib/Antiphon.Nightly/NightlyRunOptions.cs#L23), [NightlyTests.cs:312](../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L312), [NightlyChunkRunner.cs:474](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L474), [NightlyTestsPlan.cs:657](../../scripts/lib/Antiphon.Nightly/NightlyTestsPlan.cs#L657), and [NightlyRun.cs:332](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L332). |
| Bootstrap continuation | `--continue-run-id` is the live-parent self-update handoff. The continuation checks the lock and parent PID/generation. The parent returns the child exit at the hop, before reaching the tests branch itself. This path makes one tests launch. See [NightlyRunLock.cs:361](../../scripts/lib/Antiphon.Nightly/NightlyRunLock.cs#L361) and [NightlyRun.cs:468](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L468). |
| Admitted Windows Incremental, same bound run and attempt | This separate lane is an intentional same-directory resume. It uses `…/candidates/<candidate>/attempts/<run-id>/incremental-tests-<attempt>`; the selection documents are immutable under the run ID. A new bound invocation into the same directory reuses journaled rows, including ordinary failures. An owed chunk can launch again if the previous process got as far as the TRX and stopped before appending its row, or if a repository-invariant row no longer proves fresh execution. A changed numeric attempt for an already sealed run ID conflicts with its selection document. This is reachable by re-entering the same admitted attempt, while the public supervisor starter still refuses the persisted identity. I found no automatic crash restart or observed reuse in this lane. See [ReleaseSelectionAttempt.cs:164](../../scripts/lib/Antiphon.Nightly/ReleaseSelectionAttempt.cs#L164), [NightlyRun.cs:517](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L517), [RcIncrementalCut.cs:66](../../scripts/lib/Antiphon.Nightly/RcIncrementalCut.cs#L66), [RcIncrementalCut.cs:277](../../scripts/lib/Antiphon.Nightly/RcIncrementalCut.cs#L277), and [RcIncrementalCut.cs:303](../../scripts/lib/Antiphon.Nightly/RcIncrementalCut.cs#L303). |

On this master, the native runner passes the top-level `<suite>-<chunk>.trx` directly to the test host. Ordinary executions targeting the same root share a pathname, so a retained alternate path requires an alternate producer, a manual copy/replay, or assembled evidence. If a second launch leaves the existing pathname untouched, the planner can accept the old report even with no alternate TRX. The investigation measured that reader behavior with a later timing record and the old TRX still present. Native test-host collision behavior and live races were outside the measurements. [NightlyChunkRunner.cs:474](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L474) · [NightlyChunkRunner.cs:568](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L568) · [NightlyChunkRunner.cs:580](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L580)

### Where `overwrite: false` came from

Blame on the round-two reviewed tip `dc4fcefdc792251af59d74f9120ecf82ac52e7f9` attributes `ProjectTrx` to `d708f1bc333ba01a469b59174d2b5cef9b616ebe` (CARD-2289). The producer assigned a nonce directory under `.watch-qual-verdicts` to a launch. It tried to copy the TRX back to the legacy pathname for the historical watcher and timing readers, and used the private path for publication when that copy failed. With an existing destination, `overwrite: false` plus the storage-error catch preserves the earlier file. The comment records the compatibility purpose. The commit text gives no separate rationale for keeping the older bytes. Round-three commit `b322952ddc6e676be8fc83478cfd6c17f7a40be2` removed that projection and restored the legacy output path. The two reader blobs, `StoppedSeedFiles.cs` and `QualificationRestart.cs`, are byte-identical on the round-two tip, round-three tip `0ffb0d74960435773ca9371ed79d46ed25dbc92e`, and the master pin. The producer history explains how that topic generated mixed evidence, while the master defect is its acceptance of such evidence. [Round-two allocation](https://github.com/michal-ciechan/Antiphon/blob/dc4fcefdc792251af59d74f9120ecf82ac52e7f9/scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L507) · [Round-two projection](https://github.com/michal-ciechan/Antiphon/blob/dc4fcefdc792251af59d74f9120ecf82ac52e7f9/scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L962) · [Round-three change](https://github.com/michal-ciechan/Antiphon/commit/b322952ddc6e676be8fc83478cfd6c17f7a40be2)

## Exact restart-planner inputs

- `qualification-plan-restart` resolves both SHAs, checks ancestry and loads release-uncapped impact (in-process or supplied). With a stopped directory it exports and reads `prior-failures-seed.json`. With `--seed` it reads that envelope and validates its content hash and source pin. It uses the serialized chunk and failure rows without reopening the source log directory. In the test, using `--seed` alone reproduced byte-identical selection and carry files. [QualificationRestart.cs:73](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L73) · [StoppedSeedFiles.cs:83](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L83)
- The exporter uses a summary prefix or root owner records for run provenance and chooses plans from the timing sibling or the run root. The plan binds run ID and source SHA. Per chunk, it reads root `<suite>-<chunk>.timing.json` and validates its suite/chunk. It then opens root `<suite>-<chunk>.trx`. Its orphan recovery also admits only recognized root names. Completion uses closed XML, a terminal summary, a finish stamp and finished result rows covering at least the planned count. Failures come from those rows. File stability checks detect bytes changing across the read. A stable old file satisfies those checks. Plan attempt, timing attempt, nested candidates, active-chunk evidence and newer mtime play no role in choosing the TRX. A finish stamp from the root TRX also takes precedence over the timing sidecar when present. [StoppedSeedFiles.cs:297](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L297) · [StoppedSeedFiles.cs:335](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L335) · [StoppedSeedFiles.cs:371](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L371) · [StoppedSeedFiles.cs:429](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L429) · [StoppedSeedFiles.cs:502](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L502)
- Classification takes a matching failure first. A completed row otherwise runs if impacted, including whole impact or an empty class list, or is skipped and carried at the old SHA. On incomplete rows the planner checks the supplied carry by suite/class even when `started=true`. An unimpacted carry can therefore skip an incomplete row. Without a matching carry the row is unrun. The duration estimator separately prefers the same top-level TRX path. The Impact executor honors skip by suite and class unless a run row or prior failure protects the chunk. [QualificationRestart.cs:117](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L117) · [QualificationRestart.cs:151](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L151) · [QualificationRestart.cs:232](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L232) · [RcImpactSelection.cs:237](../../scripts/lib/Antiphon.Nightly/RcImpactSelection.cs#L237)

## Other readers

| Reader | Evidence and behavior |
|---|---|
| `export-nightly-stopped-run-seed` and stopped-seed intake | The planner uses the same exporter. `PriorFailureHistory.InitializeDispatch` consumes its serialized failure and completion observations with source acknowledgement and age checks. This failed-first path provides ordering, while the restart planner is what converts completion into skip credit. [NightlySeedCommands.cs:108](../../scripts/lib/Antiphon.Nightly/NightlySeedCommands.cs#L108) · [PriorFailureHistory.cs:757](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L757) |
| `export-nightly-prior-failures` | Reads a **closed** summary's chunk `trx` and `execution` references when present. Otherwise it estimates paths from the legacy root naming and tries fixed root discovery filenames. It checks coverage, planned counts and nonzero/failed summary evidence, and may report unresolved membership instead of recovering the nested failing method. Re-exporting the retained round-three fixtures on master yielded two known classes in the normal fixture, including `Fixture.ReaderTests`, and only `Fixture.DiagnosticOnlyTests` in the mixed fixture. Both had an unresolved `short-trx` fallback and hashed only the root TRX. [PriorFailureHistory.cs:370](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L370) · [PriorFailureHistory.cs:477](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L477) · [PriorFailureHistory.cs:510](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L510) · [PriorFailureHistory.cs:603](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L603) |
| Legacy `watch-qual` and timing rollup | The watcher scans immediate children by mtime and remembers each seen full pathname, so neither a nested failure nor a new result at an already seen path generates a new alert. On a fresh `--once` state the mixed fixture recorded one seen path with no failure line, while the root-failure control emitted `FAILURES antiphon-g-one.trx: 1 failed :: ReaderTests 1`. The test-phase rollup also scans the root, using executed-manifest TRX paths to tag the rows it reads. [WatchQual.cs:122](../../scripts/lib/Antiphon.Nightly/WatchQual.cs#L122) · [WatchQual.cs:205](../../scripts/lib/Antiphon.Nightly/WatchQual.cs#L205) · [TestPhaseRunSummary.cs:250](../../scripts/lib/Antiphon.Nightly/TestPhaseRunSummary.cs#L250) · [TestPhaseRunSummary.cs:397](../../scripts/lib/Antiphon.Nightly/TestPhaseRunSummary.cs#L397) |
| Supervisor heartbeat and `qualification-observe` | The supervisor counts physical `.trx` files recursively across the supplied log and state roots, including hidden descendants. Round-three retained master heartbeat records show `trx=1` on the normal fixture and `trx=2` on the mixed fixture for one logical chunk. This is a progress count. `qualification-observe` reads lock, supervisor identity, heartbeat and bound run state and gets `testsPassed` from run state. The active-chunk record is an overwritten Active/Idle pointer bound to run, attempt and plan digest, with generation counting within a run and attempt. It carries no TRX path or per-chunk completion history. [QualificationSupervisor.cs:147](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L147) · [QualificationSupervisor.cs:222](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L222) · [QualificationSupervisor.cs:686](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L686) · [QualificationSupervisor.cs:772](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L772) · [QualificationHeartbeat.cs:805](../../scripts/lib/Antiphon.Nightly/QualificationHeartbeat.cs#L805) |

## Reproduction and controls

Executed the compiled master CLI against a detached scratch worktree on server2. The first fixture was copied from Final Review `0428b933` at `/tmp/card-2289-review-0428b933.8xOS3aWe/stopped`, with its original old and new refs. It uses the same XML timestamps for both TRXs and names attempt `2` in the plan. An independent fixture advanced both the nested XML timestamps and mtime by five minutes. Both exited zero and printed:

```text
COUNTS failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0
ESTIMATE run=0 chunks 0.00:00:00 (0 from the stopped run's TRX, 0 at its mean 60 s)
```

Both wrote an empty `restart.run`, one `restart.skip` row for `antiphon/g-one` with the old SHA, and no `failedTests`. The stopped-run golden used by `StoppedSeedCases` exported **21 chunks, 11 completed, 6 failed test identities** from its ordinary layout. The pinned source and review comparison used the public reports via `scripts/antiphon delegate status 0428b933` and `scripts/antiphon delegate status 65154fda`. The latter reports 32/32 byte comparisons across the compatibility readers. [Existing one-chunk fixture shape](../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs#L189) · [Stopped-seed golden harness](../../tests/Antiphon.Tests/Scripts/Nightly/StoppedSeedCases.cs#L31)

| Case (empty complete impact, no carry) | Measured planner decision | Outcome required by the card |
|---|---|---|
| Earlier pass at root, later failure nested | Skipped as passed, 0 selected | Select as failed if the current attempt is established. |
| Earlier failure at root, later pass nested | Failed, 1 selected | Use the current pass if it is established, then apply impact. |
| Earlier pass at root, later launch timing and no new TRX | Skipped as passed, 0 selected | Select as unrun if there is no current terminal result. |
| Two attempts racing | Code reconstruction: with an existing projection the fixed root drives the verdict, and a stable file from either contender can satisfy the reader. No live race was run. | With ambiguous ownership, withhold pass credit and select as failed or unrun. |
| Whole run restarted in a fresh directory, with a current root failure | The fresh-root failure control selected 1 failed chunk. The prior root was outside its inputs. | Classify from the fresh run's evidence. |
| Nested failure only, root absent | Unrun, 1 selected and zero failed test identities | Retain failed classification if current ownership is established. |

### Runnable fixture recipe

Run this from a detached scratch worktree at the pin above. It creates a one-chunk stopped run, gives the nested failure a later XML finish and mtime, and checks the seed, selection, and carry. To reproduce the existing controls, run in a fresh scratch directory with the root and nested outcomes from the table. For the crash row keep the root pass, omit the nested file and add root `antiphon-g-one.timing.json` with suite `antiphon`, chunk `g-one`, attempt `2`, `lastPhase: "run"` and `startedAt` later than the root TRX finish.

```sh
repo=$(pwd)
fixture=$(mktemp -d)
node - "$repo" "$fixture" <<'JS'
const fs = require("node:fs");
const path = require("node:path");
const { execFileSync } = require("node:child_process");
const [repo, fixture] = process.argv.slice(2);
const old = execFileSync("git", ["-C", repo, "rev-parse", "HEAD^"], { encoding: "utf8" }).trim();
const run = path.join(fixture, "run");
const nested = path.join(run, ".watch-qual-verdicts", "9b71223166e443f29ab85bfd8e54b7b0");
fs.mkdirSync(nested, { recursive: true });
const json = (file, data) => fs.writeFileSync(file, JSON.stringify(data));
const start = Date.now() - 2 * 60 * 60 * 1000;
const stamp = ms => new Date(ms).toISOString();
json(path.join(run, "owner.json"), { runId: "rc-stopped", candidateId: "rc-fixture", sha: old, startedAt: stamp(start) });
json(path.join(run, "groups-planned-antiphon.json"), {
    version: 1, runId: "rc-stopped", attempt: "2", suite: "antiphon", sourceDigest: old,
    groups: [{ chunk: "g-one", classes: ["Fixture.ReaderTests"], plannedTestIds: ["g-one"] }]
});
json(path.join(fixture, "impact.json"), {
    ok: true, mode: "release-uncapped", schema: 1, complete: true, classes: [], filters: [], owed: []
});
for (const [root, outcome, began] of [[run, "Passed", start], [nested, "Failed", start + 300000]]) {
    const finish = began + 60000;
    const file = path.join(root, "antiphon-g-one.trx");
    fs.writeFileSync(file, `<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Times start="${stamp(began)}" finish="${stamp(finish)}"/>
<ResultSummary outcome="${outcome === "Passed" ? "Completed" : "Failed"}"><Counters total="1" executed="1"/></ResultSummary>
<TestDefinitions><UnitTest id="g-one"><TestMethod className="Fixture.ReaderTests" name="Read"/></UnitTest></TestDefinitions>
<Results><UnitTestResult testId="g-one" outcome="${outcome}"/></Results></TestRun>`);
    fs.utimesSync(file, finish / 1000, finish / 1000);
}
JS
scripts/antiphon qualification-plan-restart --stopped-run-directory "$fixture/run" \
    --old-sha "$(git rev-parse HEAD^)" --new-sha "$(git rev-parse HEAD)" \
    --repo "$repo" --impacted "$fixture/impact.json" --output-directory "$fixture/plan"
node - "$fixture/plan" <<'JS'
const assert = require("node:assert/strict");
const fs = require("node:fs");
const read = name => JSON.parse(fs.readFileSync(process.argv[2] + "/" + name));
const selection = read("restart-selection.json").restart;
assert.deepEqual(selection.run, []);
assert.equal(selection.skip[0].chunk, "g-one");
assert.deepEqual(read("restart-carry.json").chunks, selection.skip);
assert.deepEqual(JSON.parse(read("prior-failures-seed.json").payload).failedTests, []);
JS
```

## Exposure in recorded runs

The documented December restart chain used different run IDs and pins (`29c42b61` and `c8c85af1`). The latter investigation quotes a current failing TRX in `…\logs\2026-12-03-0025-c8c85af1` and identifies earlier progress as “passed or carried.” The exact earlier chunk receipt is unavailable. The older Full reports name a concrete root for `3528e6b1` and `419ed669`, and the documented next launch consumes a seed from that root with a new run ID. The 2026-11-16 investigation documents the operator's supervised relaunch path and separately scoped diagnostic evidence. Searches of those histories and checked-in restart docs found no production log-root reuse with two native attempts of the same chunk. [December restart chain](2026-12-03-why-missed-replay-scorer-wrong-alias-timeout.md#introducing-commit-and-card) · [Current failure path](2026-12-03-why-missed-phone-home-dispatch-failure-test.md#introducing-commit-and-card) · [Run 3528e6b1](2026-11-22-rc-run-3528e6b1-final-analysis.md#source-and-verdict) · [Run 419ed669 and fresh-ID launch](2026-11-30-continuous-master-rc-impact-flow.md#d-gaps-ranked) · [Earlier rerun investigation](2026-11-16-rerun-only-failed-and-dirty-chunks.md#decision-table)

Past shadowing looks unlikely through the ordinary fresh-run workflow. Frequency of direct/manual or admitted incremental same-root use is unknown. A desktop audit would need launch records, bound plan and executed-manifest identities, per-chunk TRX generations, and the matching restart seed and carry. The evidence would have to establish a later failed or incomplete launch for a chunk the planner skipped on an earlier result.

## Not done, noted

For Plan, bind pass credit to a proven current run/attempt/suite/chunk producer, use mtime and active-chunk state only as corroboration, and rerun when ownership is ambiguous, including any inherited carry.
