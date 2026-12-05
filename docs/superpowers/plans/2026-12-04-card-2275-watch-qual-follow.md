# CARD-2275 S2 qualification follow verification

The watcher emits run-bound results and retains the last emitted chunk result across Monitor windows. The selection is bounded to the legacy and follow watcher, the named repository guards, and the impacted nightly live-lane row. No full assembly is selected. The new code uses the existing platform-aware record reads and process identity checks.

The full task base is `9187b163ad460880cb72ba5b93b95f4c77e39376`. The landed delegate-watch verification plan covers S1.

- V-1. Strict CLI admission and matching schedule, heartbeat, timing and state bindings. The red witness exercises the public parser and watcher with a mismatched heartbeat.
- V-2. Re-arm transitions, complete per-test lines, flushed output and retry after bad input.
- V-3. Stale, running over budget, progress heartbeat and bounded exit including saved state.
- V-4. Bound terminal records, completion verdict and abort evidence. Verify the legacy watchdog view through the same class.
- V-5. Re-arm reconciles a complete TRX written inside the live poll's minimum file age. A first poll checks that the TRX is complete and stable, then reports the saved pending-to-passed transition.
- V-6. With `--until never`, the progress heartbeat keeps its interval after announcing the terminal event once.
- V-7. Native watchdog timeouts and script command failures emit `FAIL` and trigger `--until any-failure`.
- V-8. The watcher reconciles result rows with the TRX summary and counters before recording a passing chunk.
- V-9. A re-arm keeps each saved baseline through read errors and flushes the recovered transition before saving it.
- V-10. Timing-root admission requires timing-specific evidence bound to the qualification run.
- V-11. A fully prepared empty impact schedule reports its durable completion and mapped exit code.
- V-12. The encoded test name fits in 200 characters. A truncation includes the TRX filename and one-based result index.
- V-13. Producer timing failures, including a previously unknown reason, trip the live failure stop.
- V-14. The watcher defers an all-skip TRX until the qualification verdict and distinguishes approved skips from an unapproved zero-test chunk.
- V-15. Re-arming across a failed TRX read preserves the reported failure and does not replay it on recovery.
- V-16. A shortened message has a result locator even with a short test name.
- V-17. A command chunk with Vitest JSON reports completion or failure according to the process exit and persists that state.
- V-18. The live watcher uses the native decision for all-skip chunks with exits 0, 2 and 8. A TRX observed before the decision stays pending.
- V-19. The legacy skip approval requires matching attempt evidence from the summary, selection or chunk row. Conflicting evidence cannot approve the skip.
- R-1. Exercise the named guards and directly matched impacted nightly classes.
- R-2. Inspect the documented Monitor command and exit map, then verify evidence-diff and the merge tree.

## Performance budget

The direct watcher cases use a fake clock and portable directory helpers. They launch no children and need no service or database. One case also checks the real filesystem with a disposable local fixture. The red run measured 740.688 seconds for the build, 9.562 seconds for the test host and 887.651 seconds overall with zero seconds of slot wait. There is no comparable p95 yet. Keep the checkpoint importer's existing deadlines and collect build, host and admission times from the fresh receipts. Budget about 15 minutes for the watcher build and row, another 2 minutes for the guards on the same build, and 2 minutes for the invariant build and row before slot waits.

Budget about 15 minutes each for the fresh-TRX red and green checks, in separate committed runs. The green rerun selects the watcher class, which directly covers the changed startup poll.

The round 2 repair uses CP-7 on the witness commit, then CP-2 through CP-4 on the repair. CP-2 and CP-6 have the same class filter. One fresh CP-2 class run covers both selections and the six repair methods. CP-1 and CP-5 remain the historical red rows. The repair adds one local journal fixture and launches no children.

The round 3 repair uses CP-8 on the witness commit and CP-9 through CP-11 on the repair. CP-9 subsumes the watcher selections in CP-2 and CP-6. CP-10 and CP-11 repeat the CP-3 and CP-4 selections. CP-1, CP-5 and CP-7 remain historical red rows. The added in-process chunk fixture writes local evidence and uses a recording launcher. The two watcher builds and the final guard runs use the same provisional budgets above.

The round 4 repair runs CP-12 on the witness commit and CP-13 through CP-15 on the repair. CP-13 covers the full watcher class and the named rc evidence class. CP-14 and CP-15 cover the same guard and impact selections as CP-10 and CP-11. CP-1, CP-5, CP-7 and CP-8 retain their historical outcomes. The new witnesses use recording launches, temporary files and a fake clock. The budget is 12 minutes for each main build and selection, 4 minutes for the guard replay and 2 minutes for the invariant project before slot waits.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | red | `tests/Antiphon.Tests -> bin-c2275-qual-red/` | follow-red | `/*/*/WatchQualTests/FollowRefusesAHeartbeatFromAnotherRun` | V-1 | Named witness fails at the missing follow behavior | 1 | 12 |
| CP-2 | follow | `tests/Antiphon.Tests -> bin-c2275-qual-green/` | follow | `/*/*/WatchQualTests/*` | V-1, V-2, V-3, V-4 | All watcher methods | 25 | 12 |
| CP-3 | follow | CP-2 | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | Every named class | 9 | 2 |
| CP-4 | follow | `tests/Antiphon.Tests.Invariants -> bin-c2275-qual-inv/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | All fixture cleanup guard methods | 1 | 2 |
| CP-5 | fresh-red | `tests/Antiphon.Tests -> bin-c2275-qual-fresh-red/` | fresh-trx-red | `/*/*/WatchQualTests/(FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines*)\|(FollowNeverKeepsItsWindowAfterOneTerminalEventAndRejectsForeignState*)` | V-5, V-6 | The complete fresh TRX is omitted on re-arm and heartbeat falls silent after completion | 2 | 12 |
| CP-6 | fresh | `tests/Antiphon.Tests -> bin-c2275-qual-fresh-green/` | fresh-trx-green | `/*/*/WatchQualTests/*` | V-1, V-2, V-3, V-4, V-5, V-6 | All 26 watcher methods | 26 | 12 |
| CP-7 | repair-red | `tests/Antiphon.Tests -> bin-c2275-qual-repair-red/` | repair-witnesses | `/*/*/WatchQualTests/(FollowReportsTerminalTimingFailures*)\|(FollowReportsTrxSummaryFailuresEvenWithPassingRows*)\|(FollowRearmsAfterUnreadableTrxAndFlushesTheSavedTransitionBeforeWritingState*)\|(FollowRefusesTheLogDirectoryAsATimingRoot*)\|(FollowCompletesAValidEmptyImpactSchedule*)\|(FollowBoundsEncodedTestNamesAndLinksToTheFullTrxResult*)` | V-7, V-8, V-9, V-10, V-11, V-12 | Each repair witness fails on the reviewed implementation | 12 | 12 |
| CP-8 | final-repair-red | `tests/Antiphon.Tests -> bin-c2275-qual-r3-red/` | round-three-witnesses | `/*/*/WatchQualTests/(FollowReportsTerminalTimingFailures*)\|(FollowUsesTheNativeVerdictForZeroExecutedPlatformSkips*)\|(FollowKeepsReportedTimeoutAndTrxDigestAcrossReadErrorAndRecovery*)\|(FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines*)` | V-13, V-14, V-15, V-16 | The four review gaps fail on the witness commit | 13 | 12 |
| CP-9 | final-repair | `tests/Antiphon.Tests -> bin-c2275-qual-r3/` | follow | `/*/*/WatchQualTests/*` | V-1 through V-16 | All watcher methods and data rows | 47 | 12 |
| CP-10 | final-repair | CP-9 | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | Every named class | 9 | 2 |
| CP-11 | final-repair | `tests/Antiphon.Tests.Invariants -> bin-c2275-qual-r3-inv/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | All fixture cleanup guard methods | 1 | 2 |
| CP-12 | round-four-red | `tests/Antiphon.Tests -> bin-c2275-qual-r4-red/` | round-four-witnesses | `/*/*/WatchQualTests/(FollowReportsClientExitWithJson*)\|(FollowUsesTheNativeVerdictForZeroExecutedPlatformSkips*)\|(FollowRequiresAttemptEvidenceForLegacySkipApproval*)` | V-17, V-18, V-19 | Each of the three review gaps fails on the witness commit | 13 | 12 |
| CP-13 | round-four | `tests/Antiphon.Tests -> bin-c2275-qual-r4/` | watch-and-evidence | `/*/*/(WatchQualTests*)\|(RcRunEvidenceTests*)/*` | V-1 through V-19 | Both full classes | 58 | 12 |
| CP-14 | round-four | CP-13 | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | Every named class | 9 | 4 |
| CP-15 | round-four | `tests/Antiphon.Tests.Invariants -> bin-c2275-qual-r4-inv/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | All fixture cleanup guard methods | 1 | 2 |
