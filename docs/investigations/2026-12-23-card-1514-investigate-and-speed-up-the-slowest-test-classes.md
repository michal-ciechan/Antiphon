# CARD-1514 — Investigate and speed up the slowest test classes

**Keep open for Plan.** Master `4e25b71ac1f71ab86e4dd52840ddc343e7c2bda8` contains several measured speedups and the timing recorder. Two things remain unverified on Windows — the current five slowest classes with per-case attribution, and recorder overhead below 2%.

Antiphon card `c92555be-65d0-45b6-a759-3d1ba5938bd2` is InProgress without a terminal verdict. Of 508 revisions, 505 are moves, including [unrelated rc repairs](../orchestration-loop.md#L1011-L1022). The three edits add instrumentation (r12), record Linux supervisor custody risk (r37) and add labels (r508).

## What consumed the time

[Windows group 10](2026-10-22-rc-group-10-timeout-debug.md#L50-L64) kept completing tests until the watchdog. Persistence took 1,473.78 s against a 52 s budget. On [server2](2026-10-22-card-1514-slow-test-profile.md#L14-L40), repeated Git calls occupied 85.85 of 169.93 summed Persistence seconds, including diagnostic reads. Initial Git setup took 10.41 s. Parallel RecoveryBoundary cases summed to 3,740.74 s in a 68.40 s run.

| Confirmed on master under `tests/Antiphon.Tests/` | Measured effect |
|---|---|
| `Application/AgentTaskLandCheckpointMatrixTests.cs:12` uses the Git limiter. Two worker crash tests stay serial in `Application/AgentTaskLandCheckpointWorkerTests.cs:12–57`. | [S3 CP-1](2026-10-23-card-1514-s3-code-evidence.md#L127-L131) matched 43 Linux cases. Elapsed time fell from 111.21 to 34.46 s. Both 1,560 s planner entries still carry the entire historical bound (`scripts/lib/nightly-class-costs.json:721–732`). |
| C665 copies a refused-cleanup snapshot (`Application/AgentTaskLandPublicationTests.Delivery.cs:35–50`). | Commit `89fccd6d7818a6d221d5ce01e847f0c7ac054247` reports 12/12 both ways, Git starts 234 → 126, summed seconds 57.3 → 42.5. No measured queue-only delay supports the old clock change. |
| Default Git templates and CARD-2593 branch checks are in `TestHelpers/LandingGitFixture.cs:58–82,384–393`. Persistence still runs failure and recovery (`Application/AgentTaskLandPersistenceFailureTests.cs:127–155`). | Task DB `24c17555-429e-4a6b-a2ed-122acb7ca63e`, Windows `c2593-diag-1` vs `20261218-190556-e0e1` CP-2, same five cases. Git starts 70 → 60, TRX wall 68.498 → 83.936 s under differing load. |
| Compose setup is shared (`Scripts/RollingVolumeRecycleScriptTests.cs:3205–3207`). Three resume methods remain native Linux, serial (`Scripts/RemoteScriptContractTests.cs:3098–3103,3143–3150,3175–3182`). | [Linux journals](2026-11-17-slow-script-test-classes-profile.md#L51-L76) cover 462/516 RemoteScript cases, 3,361 s summed. [CARD-1984](../superpowers/reviews/2026-11-18-card-1984-r2-final-review.md#L57) left this class outside its selection. |

## Retained Windows rankings

Ranked separately by summed TRX seconds. Overlapping cases count individually.

| Full `d47848cc` after checkpoint split | Cases | Sum / p95 (s) | Subset `b8cbfb24` after shared Compose | Sum / max (s) |
|---|---:|---:|---|---:|
| AgentTaskLandDeliveryE2ETests | 53 | 8,106 / 227.2 | RemoteScriptContractTests | 1,232.17 / 54.66 |
| LandNonCodeSkipTests | 111 | 2,032 / 33.4 | RollingVolumeRecycleScriptTests | 1,183.16 / 166.11 |
| DispatchBaseWarningDeliveryE2ETests | 13 | 1,927 / 227.3 | LandGraphEvaluationTests | 556.66 / 82.57 |
| AgentTaskLandPersistenceFailureTests | 52 | 1,695 / 41.1 | PostLandMutationAdmissionTests | 481.92 / 51.92 |
| AgentTaskLandRemovalMatrixTests | 52 | 1,444 / 34.4 | LandNonCodeSkipTests | 478.20 / 64.53 |

* Full predates shared Compose. Publication ranked 11th (1,306 s), Matrix 18th (1,120 s). Sixth also rounds to 1,444 s. Task `8cf13b6c`, commit `e7a0b7ac14df91fe135abeede8a20b912b51da9d`, `docs/investigations/2026-11-01-test-timing-stats-d47848cc.md:5–15,26,146–169` covers 22,780 results with incomplete phases.
* I sorted the 370 populated Windows B totals from [CARD-2082's 388-class subset](../superpowers/plans/2026-11-26-card-2082-class-timing.md#L3-L7) (lines 383, 389, 145, 162, 148). It omits all three original landing classes. The full export and desktop TRX are unavailable in this mirror.

## Verification gap

The recorder opts in at `tests/Shared/TestTiming.cs:185–190`. Under `scripts/lib/Antiphon.Nightly/`, `TestPhaseManifests.cs:286,533` records planned and executed groups and `TestPhaseRunSummary.cs:441–491` writes JSON, CSV and Markdown.

The [original preflight](../superpowers/plans/2026-10-23-card-1514-test-timing-instrumentation-plan.md#L432-L434) requires median and upper bound below 2%. Windows task `399d76fc-bc09-46c0-9afe-c7d0ac3cc1a7` recorded CP-8 at 27/28, upper 2.294579%. I sorted the nine stored pairs in `TestHelpers/PairedOverheadStatisticsTests.cs:138–174`. The fifth values are **6.7031% wall and 1.9698% CPU**. Both pass today's 10% and 5% median limits. The upper bound is logged only (`PairedOverheadStatistics.cs:44–72`, `TestTimingChokePointTests.cs:205–237`). This reproduces the acceptance gap. Current Windows overhead remains unknown.

* **Ranking evidence** needs one recent complete Windows run's TRX, group manifests, phase journals and host/load identity. Join by native ID per `docs/testing-and-build.md:2513`. Keep group wall separate. Defender, memory pressure and limiter wait shares remain unknown.
* **Windows CP-8** still appears owed at `docs/testing-and-build.md:2515`. Counting source arguments for the [original six classes](../superpowers/plans/2026-10-23-card-1514-windows-timing-repair-plan.md#L40) gives 33 `C1514T_*` cases in Antiphon.Tests plus one custody case in Antiphon.Tests.Checkpoints (`Antiphon.Tests.csproj:315`, `Antiphon.Tests.Checkpoints.csproj:36`). The old 28-case row is stale. Retain `C1514T_Overhead` raw pairs and the real PS5.1 result.

No build, test or live qualification ran here. Evidence and test-only work require no server restart or runner rollout.

## Not done, noted

Limit the next plan to Windows evidence and the first repeated test cost it confirms, preserving witnesses and watchdogs.
