# CARD-1891 — RC admission counters for inconclusive, aborted and disconnected runs

Plan only. No product code in this dispatch. One artifact.

Source read: task HEAD `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b` and `origin/master` `1088d7c73dad6af042ad409560f5d27faae3c29f` (fetched this dispatch). `scripts/lib/Antiphon.Nightly/RcAdmission.cs`, `tests/Antiphon.Tests/Scripts/RcAdmissionEvidenceFixture.cs`, `tests/Antiphon.Tests.Scripts/Scripts/RcHistoricalAdmissionTests.cs`, `tests/Antiphon.Tests/Scripts/RcReleaseBaselineTests.cs` and `docs/release-gates.md` are identical between those two SHAs. Card text is CARD-1891 (board Antiphon, Backlog, revision recorded as 1). History is one content edit: the 2026-11-26 label sweep. Triage delegate `10253e1b` named this counter hole and said SHA and run-id binding is already in `Read`.

`git log origin/master --grep=CARD-1891` is empty. `git log origin/master -S inconclusive` and `-S passedButRunAborted` on `RcAdmission.cs` are empty. The three counters are still unchecked on master.

Lane: the Code task's host. No `--runner` and no `--platform`. Runner defaults were read (revision 2); this plan does not pin a host. Checkpoints below are in-process and OS-unpinned.

## Collisions

CARD-1882 is in Review. Its latest tip `origin/feat/card-task-c913e8aa` `ed31415d99b1b939f3b15095f518cdf17500ca62` differs from `origin/master` `1088d7c7` only in:

- `docs/superpowers/plans/2026-11-17-card-1882-file-19-amendment.md`
- `docs/superpowers/reviews/2026-11-17-card-1882-file-19-amendment-review.md`

That amendment says the admission coverage list is a different closure and that the amendment does not touch it. The CARD-1882 deciding-file roster (impacted-classes, release-impact, `ReleaseImpactProjectGraph.cs`, the evaluator, the canonicalizer, the derived-index driver and its project files, `Directory.Build.props`, `Directory.Build.targets`, `tests/Shared/CheckpointRepeat.targets`, `tests/derived-impact-index.json`) is not this slice.

CARD-1883 is in Review. Its latest tip `origin/feat/card-task-0ca7a8e1` `d53c176b1039a998c99000bde38e57d640c6614e` differs from `origin/master` `1088d7c7` only in:

- `docs/superpowers/plans/2026-11-16-card-1883-reflection-witness-plan.md`
- `docs/superpowers/reviews/2026-11-17-card-1883-review-r2.md`
- `tests/Antiphon.Tests/Scripts/ReleaseImpactProjectGraph.cs`
- `tests/Antiphon.Tests/Scripts/ReleaseImpactProjectTests.cs`

This slice does not edit any path in those two lists, does not edit `RequiredAlgorithmPaths` or `AlgorithmCoverage`, and does not regenerate `tests/derived-impact-index.json`. If a drift test fails because of this diff, stop and report it. Do not hand-edit the index.

## Decisions

D-1. Extend the existing zero-attribute check in `RcAdmission.ReadTrx`. The `Counters` element already requires `total`, `executed` and `passed` to equal the case count, and `failed`, `error`, `timeout`, `aborted` and `notExecuted` to be the text `0` (`RcAdmission.cs` lines 341-345). Add `inconclusive`, `passedButRunAborted` and `disconnected` to that second list. The refusal text stays `admission-trx-counters`. `Read` already copies that message into `RcAdmissionResult.Reasons` (the catch at lines 500-503) and sets `Eligible` false. `Admitted` stays false, `Dirty` and `ForceFull` stay true, and `GateCredit` stays false.

Rejected: a distinct reason string per counter. Nothing branches on a suffix, and the five counters already checked share this one token. Rejected: treating a missing attribute as zero. `XmlReader.GetAttribute` returns null when the attribute is absent, and null is already a refusal for the five existing counters. A sealed proof that omits the attribute is not proof the count is zero. Rejected: also requiring `warning`, `notRunnable`, `completed`, `inProgress` or `pending`. The CARD-1836 S5b advisory names a closed set, and `notExecuted`, `timeout` and `aborted` are already in it.

D-2. Per-result outcomes stay as they are. `ReadTrx` still returns each `UnitTestResult` outcome, and `CarryAdmissionDecision` still requires every outcome to be `Passed` (`cases-not-passed`). The new check fires on the summary element while every result outcome remains `Passed`, which is the hole: `ReadTrx` throws before `CarryAdmissionDecision`, so the reason is `admission-trx-counters` and the result does not also carry `cases-not-passed`.

D-3. The happy-path fixture gains the three attributes at `0` in the same commit as the production check. `RcAdmissionEvidenceFixture.Trx` (line 144) is the corpus `FreezeAndRead` exports. Without those attributes every current eligible read would start refusing.

D-4. The planner's pass label is out of this slice. `NightlyChunkRunner` initially sets a timed-out row's `result` to `TIMEOUT` (line 618). When the native verdict says the tests passed and the exit is tolerated with complete coverage, it rewrites that row to `pass` (lines 721-723). A later timeout forces `TestsPassed` false through `NightlyWatchdog.TimeoutDisposition` (`NightlyWatchdog.cs` line 227). `NightlyChunkRunner` overwrites that row result to `FAIL` only for a completed hang (line 778) or an idle hang (line 811). A green TRX followed by a non-hang timeout can therefore keep the pass label. `RcChunkReceipt.Reusable` still refuses a `timedOut` row (line 235). `RcAdmission.Read` does not read the suite row, `timedOut`, or the planner. This slice refuses the TRX shape that records that abort on the summary (`passedButRunAborted` or `disconnected`, or `inconclusive`) even when every result says `Passed`. It does not edit `NightlyChunkRunner`, `NightlyWatchdog` or `RcChunkReceipt`.

D-5. Admission stays inert. `AlgorithmCoverage` hard-codes `Complete = false` (line 123). `Read` sets `Admitted` only when `Eligible` is true and coverage is complete (line 506). There is no launch caller. This slice does not set coverage complete, does not import a live run, and does not touch qualification run `9d694af1` or `C:\Antiphon\releases`.

D-6. Document the counter precondition in `docs/release-gates.md` as a new section `## RC admission counters (CARD-1891)`, inserted immediately before `## Tag and promotion backing (CARD-1820 S5, decision D-5)`. Do not edit the tag-backing section. The new section states: historical carry admission is inert; `total`, `executed` and `passed` equal the case count; `failed`, `error`, `timeout`, `aborted`, `notExecuted`, `inconclusive`, `passedButRunAborted` and `disconnected` are each the text `0`; a missing attribute is not zero; the reason is `admission-trx-counters`; each result outcome must still be `Passed`; a planner pass label is not admission evidence.

D-7. The other CARD-1891 advisories stay on the card. SHA and run id are already bound: `Read` requires `sourceSha == expectedSha` and `runId == expectedRunId` (lines 376-378). Empty import, a second unnamed TRX, the production clock, and the 1,163-chunk timing are not this slice.

Verification is in this plan, so the next stage is code (D-8). TestDesign is not a separate stage for these three counters.

## Ground truth

| Assumption | What the code does on `origin/master` `1088d7c7` |
|---|---|
| `inconclusive`, `passedButRunAborted` and `disconnected` are unchecked | True. Line 345 checks only `failed`, `error`, `timeout`, `aborted`, `notExecuted`. |
| A nonzero value of one of those three, with every `UnitTestResult` outcome `Passed` and the five checked counters at `0`, is still eligible | True. `ReadTrx` ignores the three attributes, and `CarryAdmissionDecision` then sees only `Passed` outcomes. |
| SHA and run id are already bound in `Read` | True. Lines 376-378. |
| Admission is off | True. Coverage `Complete` is false. `Admitted` requires eligible coverage. `RcAdmissionResult.GateCredit` is left false. |
| A fix is already on master | False. No `CARD-1891` commit. No `inconclusive` or `passedButRunAborted` hit in this file's history. |
| The planner can label a green TRX plus a timeout as `pass` | True for the suite row, under D-4. Admission does not read that label. |
| CARD-1882 or CARD-1883 already edits this counter line | False. Their unmerged tips are the files in Collisions. |

Existing tests affected: none for the CARD-1782 impacted-classes table. No migration, public DTO, route, operation label, remote script function or statement budget. The shared fixture is named in S2 because `RcReleaseBaselineTests` calls `FreezeAndRead` on it.

Architecture: not a structural change. The counter rule stays inside `ReadTrx`, which already owns the TRX admission precondition. No new project, dependency or caller. The deletion test does not apply.

## Slices

S1, red witness, commit and push before S2. Edit only `tests/Antiphon.Tests.Scripts/Scripts/RcHistoricalAdmissionTests.cs`.

Add one method, `NonzeroOrMissingSummaryCounterRefuses`, with three `[Arguments]` rows: `inconclusive`, `passedButRunAborted`, `disconnected`. TUnit must report three results. A loop inside one method is the wrong shape: `Min` counts results, and one method would hide two of the counters.

Each argument uses `Reader()`, then rewrites `reader.Retained("chunk.trx")` before `FreezeAndRead`, the same way `ChangedEnvelopeHistoryAndOriginChainRefuse` overwrites that file. The rewrite leaves the document well-formed, leaves the single `UnitTestResult` outcome `Passed`, and leaves `total`, `executed` and `passed` equal to `1` and `failed`, `error`, `timeout`, `aborted` and `notExecuted` equal to `0`.

Two reads per argument:

1. The named counter is the text `1`. If the fixture already contains `name="0"`, replace that value. If it does not, insert one `name="1"` attribute on the `Counters` element. `FreezeAndRead` returns `Eligible` false, `Admitted` false, `ForceFull` true, `GateCredit` false, and `Reasons` contains `admission-trx-counters`. `Reasons` does not contain `cases-not-passed`.
2. The named attribute is absent, and the XML is still well-formed. The same assertions.

On S1 the fixture lacks the three attributes, so both reads stay eligible today. The new method is red because `Eligible` is still true. `Admitted` is already false on a healthy read (`Reader` asserts `Eligible && !Admitted && ForceFull`). An assertion that only checks `Admitted` is a stub. A parse error whose message is not `admission-trx-counters` is also a stub. Zero discovered results are not red.

Do not edit `RcAdmission.cs` or the fixture in S1. Do not change `[Timeout(120_000)]`.

S2, the check, commit and push after S1 is red for the reason above. Edit only:

- `scripts/lib/Antiphon.Nightly/RcAdmission.cs` line 345: add the three names to the zero-attribute array. No other statement in `Read` or `ReadTrx`.
- `tests/Antiphon.Tests/Scripts/RcAdmissionEvidenceFixture.cs` line 144: the `Counters` element also carries `inconclusive="0" passedButRunAborted="0" disconnected="0"`.
- `docs/release-gates.md`: the section in D-6.

Do not edit the S1 test. The same rewrite helper is red against the old fixture and green against the new one: after S2 the value `1` replaces a real `0`, and removing that one attribute leaves the other two at `0`, which still refuses.

## Verification design

### Witnesses

| Id | What it proves |
|---|---|
| V-1 | Each of the three counters at `1`, with every result `Passed` and the five existing zero counters at `0`, makes `Read` ineligible with `admission-trx-counters` and without `cases-not-passed`. |
| V-2 | Each of the three counters omitted makes the same refusal. |
| V-3 | The updated fixture still has an eligible read with incomplete coverage (`Eligible` true, `Admitted` false, `ForceFull` true) through the existing methods on `RcHistoricalAdmissionTests`. |
| V-4 | `RcReleaseBaselineTests` still builds its two sealed corpora through `FreezeAndRead`. |

### Red run

Unlisted, with this reason: prove V-1 and V-2 fail before the production check. After the S1 commit, one build-slot invocation of the new method only:

`/*/*/RcHistoricalAdmissionTests/NonzeroOrMissingSummaryCounterRefuses`

Project `tests/Antiphon.Tests.Scripts`, native default output (no `-o` / `OutputPath`). Expect 3 executed, 3 failed, 0 skipped. Any other failure, or zero executed, stops S2. This run is not a checkpoint row.

### Checkpoints

Closed list. Both rows run after S2 is committed, on that commit, with `--expected-source-sha` set to that HEAD. Lane is the Code host. No `--runner`, no `--platform`.

No other class name starts with `RcHistoricalAdmissionTests` or `RcReleaseBaselineTests`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c1891-scripts/` | admission-counters | `/*/*/RcHistoricalAdmissionTests/*` | V-1, V-2, V-3 | 7 existing methods plus 3 argument results, 0 failed/skipped | 10 | 8 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c1891-baseline/` | baseline-fixture | `/*/*/RcReleaseBaselineTests/*` | V-4 | all 3 methods, 0 failed/skipped | 3 | 6 |

`Min` 10 is seven current `[Test]` methods plus three argument results. `Min` 3 is the three current baseline methods. Both classes are `[Category("Integration")]` with `[ParallelLimiter<GitProcessSpawnLimit>]`. They are not Unit-shard rows. The rows do not share a build.

### Cost

Ordinary Code floor is 14 minutes, the sum of `EstimatedMinutes`. The red run is extra and unlisted. `--expect-about` for Code is that floor plus authoring. No `totalTimeoutMinutes` header. Let the checkpoint tool derive the total.

## Performance budget

Selection: CP-1 is `RcHistoricalAdmissionTests` (10 results after S2). CP-2 is `RcReleaseBaselineTests` (3 results). No Unit lane, no namespace sweep, no downstream project beyond the two test projects that already compile the fixture. `Antiphon.Tests.Scripts` links `RcAdmissionEvidenceFixture.cs`; `Antiphon.Tests` compiles that file directly.

Durations are UNMEASURED on this dispatch (n=0). CP-2's 6 minutes is the allowance recorded for this class in `docs/superpowers/plans/2026-11-12-card-1836-incremental-activation-plan.md` CP-7, not a new sample. CP-1's 8 minutes is a planning allowance for the class that contains `CollisionAndAlgorithmCoverageForceFull` (one commit per required algorithm path) plus the new method's two `FreezeAndRead` calls per argument. Neither number is a p95. The first Code run records executed counts, wall time and the phase journal. Do not raise `[Timeout(120_000)]` on either class. A result that hits that cap is a failure to report.

The checkpoint importer's per-row floor `max(15, 3 × estimate)` is the named tooling exception until that sample exists (24 minutes for CP-1, 18 minutes for CP-2). It is not an R5 measured budget. No row, selection or batch is expected to pass 30 minutes. A run that does gets a Debug task rather than a wider timeout.

Phases: no container, AppHost, migration, snapshot or external call. Each test builds its own `RcInputFixtureRepository` under the fixture temp root and disposes it. There is no once-per-assembly shared fixture. Build time and build-slot wait are reported on the `CHECKPOINT` line and are not part of the 8 and 6 minute test allowances. Recording is the row TRX and the `CHECKPOINT` line. In-process git is bounded by `GitProcessSpawnLimit` inside each test process.

## Restart and activation

No restart, no settings change, no qualification launch, no admission switch. A master land of this slice does not activate historical carry. Coverage stays incomplete and `GateCredit` stays false. Do not read or write qualification run `9d694af1` or `C:\Antiphon\releases`.

## Risks

- Asserting only `Admitted` or `ForceFull` stays green on today's code. V-1 and V-2 assert `Eligible` false and the reason token.
- A broken attribute edit throws a parse message instead of `admission-trx-counters`. That fails V-1/V-2 and is fixed in the test rewrite, not by widening `ReadTrx`.
- Forgetting the three `="0"` attributes on the fixture makes every current eligible read red. CP-1's existing eligible methods and CP-2 catch that.
- Editing `NightlyChunkRunner` to stop the pass-label rewrite is a different card. D-4 keeps it out.
- Setting `AlgorithmCoverage.Complete` true, or pointing this change at the live qualification tree, would turn a counter check into activation. D-5 forbids both.

## Complexity

Small. One array, one fixture string, one test method, one documentation section.
