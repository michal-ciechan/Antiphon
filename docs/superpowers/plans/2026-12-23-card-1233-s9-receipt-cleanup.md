# CARD-1233 S9 receipt child cleanup

This updates [S9 / W9](2026-10-20-card-1233-bounded-helper-remaining-plan.md) for
base `2a799bef58352d3980296b25bbca85f85482a80f`. The routing class retired in
`3937ffdb7f` and the tracked stamp caller F4 retired in `936a8d126b`.
The old CP-9 selector is recorded in `tests/checkpoint-retired-selections.json`.
F5 remains in CheckpointReceiptSafetyTests, compiled by Antiphon.Tests.Checkpoints.

Run CP-9 before and after the repair. Exercise the receipt launcher with the
staged harness. Each case first checks exit 37 and both streams. In LiveRoot,
stop only the middle process after readiness to leave the grandchild outside
the root's tree walk. In ExitedStderr, observe root exit with stderr held open.
Both must hit the eight-second watchdog before the fix. Afterward require the
four-second timeout result (-1 and HUNG), return before six seconds including
at most one second of reap, and no surviving recorded process within another
two seconds. Rescue on failure cannot earn credit. Windows R-2 remains separate.

The green run also selects the other ten receipt cases once and the Final
profile and impacted-classes rows. Serial rows keep Pty separate. Use committed
HEAD and inspect each TRX, including both argument names in CP-9.

## Performance budget

Each W9 case uses two private directories and four dotnet starts (one control,
then three related processes). Real inherited pipes require OS processes.
Allow roughly 2.4 s of starts on a slow Windows host, three inside the fault
budget. The test has a provisional 12 s outer limit for control, watchdog
and rescue. The readiness file and recorded process transitions drive the
probe. Poll at 20 ms only while a signal is outstanding. No host or DB setup.
Share the checkpoint build across both receipt rows. Estimates include builds,
exclude slot admission, and remain provisional pending comparable CARD-1233
samples from these two invocations and the next rc. Keep durations in TRX,
build and admission in report.json, and process spans in test timing when enabled.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-9 | S9 | `tests/Antiphon.Tests.Checkpoints -> bin-c1233-s9/` | receipt | `/*/Antiphon.Tests.Checkpoints/CheckpointReceiptSafetyTests/C1233_FailurePaths*` | W9 | 2 watchdog failures before repair, both pass after | 2 | 5 | true |
| CP-Receipts | Final | `tests/Antiphon.Tests.Checkpoints -> bin-c1233-s9/` | receipt | `/*/Antiphon.Tests.Checkpoints/CheckpointReceiptSafetyTests/(linux_fifo*)\|(symlink_and_directory*)\|(malformed_*)\|(reused_*)\|(receipt_row_and_build*)` | F5 receipt outcomes | 10 passed | 10 | 1 | true |
| CP-Guards | Final | `tests/Antiphon.Tests -> bin-c1233-guards/` | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ProcessSpawnLimitTests*)/*` | Final and spawn limits | all ten classes, zero failures or skips | 10 | 7 | true |
| CP-Cleanup | Final | `tests/Antiphon.Tests.Invariants -> bin-c1233-cleanup/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | fixture cleanup | 1 passed | 1 | 2 | true |
| CP-Runner | Final | `tests/Antiphon.SessionRunner.Tests -> bin-c1233-runner/` | spawn | `/*/*/ProcessSpawnLimitTests/*` | runner spawn limits | 2 passed | 2 | 2 | true |
| CP-Pty | Final | `tests/Antiphon.Agents.Pty.Tests -> bin-c1233-pty/` | spawn | `/*/*/ProcessSpawnLimitTests/*` | Pty spawn limits | 1 passed | 1 | 2 | true |
