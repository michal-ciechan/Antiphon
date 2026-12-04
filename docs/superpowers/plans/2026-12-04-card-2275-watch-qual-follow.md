# CARD-2275 S2 qualification follow verification

The watcher emits run-bound results and retains the last emitted chunk result across Monitor windows. The selection is bounded to the legacy and follow watcher, the named repository guards, and the impacted nightly live-lane row. No full assembly is selected. The new code uses the existing platform-aware record reads and process identity checks.

The full task base is `9187b163ad460880cb72ba5b93b95f4c77e39376`. The landed delegate-watch verification plan covers S1.

- V-1. Strict CLI admission and matching schedule, heartbeat, timing and state bindings. The red witness exercises the public parser and watcher with a mismatched heartbeat.
- V-2. Re-arm transitions, complete per-test lines, flushed output and retry after bad input.
- V-3. Stale, running over budget, progress heartbeat and bounded exit including saved state.
- V-4. Bound terminal records, completion verdict and abort evidence. Verify the legacy watchdog view through the same class.
- V-5. Re-arm reconciles a complete TRX written inside the live poll's minimum file age. A first poll checks that the TRX is complete and stable, then reports the saved pending-to-passed transition.
- V-6. With `--until never`, the progress heartbeat keeps its interval after announcing the terminal event once.
- R-1. Exercise the named guards and directly matched impacted nightly classes.
- R-2. Inspect the documented Monitor command and exit map, then verify evidence-diff and the merge tree.

## Performance budget

The direct watcher cases use a fake clock and portable directory helpers. They launch no children and need no service or database. One case also checks the real filesystem with a disposable local fixture. The red run measured 740.688 seconds for the build, 9.562 seconds for the test host and 887.651 seconds overall with zero seconds of slot wait. There is no comparable p95 yet. Keep the checkpoint importer's existing deadlines and collect build, host and admission times from the fresh receipts. Budget about 15 minutes for the watcher build and row, another 2 minutes for the guards on the same build, and 2 minutes for the invariant build and row before slot waits.

Budget about 15 minutes each for the fresh-TRX red and green checks, in separate committed runs. The green rerun selects the watcher class, which directly covers the changed startup poll.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | red | `tests/Antiphon.Tests -> bin-c2275-qual-red/` | follow-red | `/*/*/WatchQualTests/FollowRefusesAHeartbeatFromAnotherRun` | V-1 | Named witness fails at the missing follow behavior | 1 | 12 |
| CP-2 | follow | `tests/Antiphon.Tests -> bin-c2275-qual-green/` | follow | `/*/*/WatchQualTests/*` | V-1, V-2, V-3, V-4 | All watcher methods | 25 | 12 |
| CP-3 | follow | CP-2 | guards | `/*/*/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | Every named class | 9 | 2 |
| CP-4 | follow | `tests/Antiphon.Tests.Invariants -> bin-c2275-qual-inv/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | All fixture cleanup guard methods | 1 | 2 |
| CP-5 | fresh-red | `tests/Antiphon.Tests -> bin-c2275-qual-fresh-red/` | fresh-trx-red | `/*/*/WatchQualTests/(FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines*)\|(FollowNeverKeepsItsWindowAfterOneTerminalEventAndRejectsForeignState*)` | V-5, V-6 | The complete fresh TRX is omitted on re-arm and heartbeat falls silent after completion | 2 | 12 |
| CP-6 | fresh | `tests/Antiphon.Tests -> bin-c2275-qual-fresh-green/` | fresh-trx-green | `/*/*/WatchQualTests/*` | V-1, V-2, V-3, V-4, V-5, V-6 | All 26 watcher methods | 26 | 12 |
