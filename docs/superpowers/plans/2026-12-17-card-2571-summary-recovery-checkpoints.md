# CARD-2571 interrupted fix-check summaries

Repair for Review `6ed4834f` at `350b26b1e05707b74f79067fc7ca474b8a6451cd`.
Use `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-summary-recovery-checkpoints.md --after red --expected-source-sha "$(git rev-parse HEAD)"` on the tests alone. Use `--after repair` on the implementation.

## Verification design

R-7 interrupts a real summary delivery after host acceptance. The accepted write stays visible when the transaction rolls back. The next sender must observe the marker and leave exactly one host write. A verified author earns an acknowledgement. A missing REST user or changed account requires an ownership warning and a durable unacknowledged attempt. No case resolves a thread or reruns the verifier. For the delayed HTTP case the run-changed notification drives worker recovery before the request can deliver. Before the repair expect three duplicate writes across four PRs, with matching worker recovery as the passing control.

The [publication plan](2026-12-16-card-2571-reply-recovery-checkpoints.md) records the wider subject. For this repair CP-9 reruns the four cases with the affected integration class, including both CP-1 cases, C282, V-1 through V-3 and R-1 through R-3 and R-6. V-1 checks same-head verification, V-2 trusted commands and V-3 author claims on push. R-1 covers excluded and wrapped claims, R-2 verdicts and publication recovery, R-3 closed runs and R-6 ambiguous thread markers. CP-2 and CP-3 cover the Final and impact guards. R-4 checks fixture cleanup and R-5 checks API snapshots. The verifier, adapters, reply intent parser, stores and schema are unchanged. No OS branch or separate manual environment is involved. Mutation discovery and controls remain pending.

## Performance budget

Use one shared polling host and database per run with separate PRs. Each new case uses in-process scripted host calls and zero CLI launches. Use the existing fixture deadlines. Budget up to 11 minutes for a cold polling build based on the previous Review's 625 s sample, a minute for four cases and four minutes for the class. Estimates are provisional pending CARD-2571 timings. Preserve slot waits, build times, TRX durations and available fixture phases in the checkpoint run directory. Unmeasured phases remain unknown.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-15 | red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-c2c4-red/` | interrupted-summary | `/*/*/ReviewPollingApiTests/C2571_an_accepted_summary_is_never_reposted_after_interruption` | R-7 | 3 duplicate-write failures before repair | 4 | 12 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-c2c4-main-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-6, R-7, C282 | all listed, 0 failed/skipped | 83 | 15 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-c2c4-main/ | final-guards | `/*/*/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | Final guards | all listed, 0 failed/skipped | 86 | 2 |
| CP-3 | repair | `tests/Antiphon.Tests.Invariants -> bin-c2571-c2c4-fixtures/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | all listed, 0 failed/skipped | 1 | 1 |
| CP-4 | repair | `tests/Antiphon.E2E -> bin-c2571-c2c4-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | all listed, 0 failed/skipped | 8 | 4 |
