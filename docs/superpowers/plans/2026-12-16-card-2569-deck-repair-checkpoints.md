# CARD-2569 deck diff selection repairs

Round 1 Review 3204365c found three defects at `1b1f7c7acd5cf4e9b968932cb8d297448d3f4f35`.
The repair retains the original V-1 through V-3 checks and adds eight regression cases.

- V-1 checks that production changes reach the reviewer, release, summary, outline, first slide and regenerated slide requests.
- V-2 checks whole-deck and slide coverage, including a missing diff.
- V-3 checks layered budget selection, validation and cache identity.
- D1 compares first write, cached open and regeneration with list and detail results. A deck created at 1,500 characters stays current at that budget. A default-budget deck becomes stale at 1,500.
- D2 checks the model input and coverage for header-like hunk lines, spaced renames, quoted UTF-8 names and repeated sections for one path.
- D3 reloads a part-stored deck with more than 12,000 characters of coverage. First write and regeneration must retain slide content while the API retains coverage. Incremental requests must also omit slide coverage.

## Performance budget

The test-only commit `7be782cc86372dcdcf31703c9b5c96d9437e093e` ran the CP-1 and CP-2 filters in 13m49s with no admission wait.
The review build took 124s and the service build took 542s. Test bodies took 1.1s and 3.6s wall time respectively.
Expect about 20 minutes for Final including the guards, provisional from this sample and the 16m35s first Review.
Use the assembly's shared Postgres fixture with one isolated clone per service case and scripted host and completion providers.
The new cases start no CLI processes. Keep the existing timeouts. Check the checkpoint report for build, slot and phase times
and the TRX for case durations. The diff and service classes are the only changed test classes.
CP-3 through CP-5 repeat the first Review's guards, including all three path matches for this repair.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | `tests/Antiphon.Server.Review.Tests -> bin-c2569-repair-final-diff/` | deck | `/*/*/ReviewDeckDiffTests/*` | V-1, V-2, V-3, D2, D3 | all listed, 0 failed | 15 | 6 |
| CP-2 | all | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2569-repair-final-service-rw-cp-2/` | service | `/*/*/ReviewDeckSlideTests/*` | D1, D3 | all listed, 0 failed | 3 | 9 |
| CP-3 | all | `tests/Antiphon.Tests.Invariants -> bin-c2569-repair-final-fixture/` | fixture | `/*/*/TestFixtureCleanupGuardTests/*` | test-fixture-cleanup | all listed, 0 failed | 1 | 2 |
| CP-4 | all | tests/Antiphon.Tests -> bin-c2569-repair-final-service/ | layering | `/*/*/C1729LayeringGuardTests/*` | layering-guard | all listed, 0 failed | 12 | 1 |
| CP-5 | all | tests/Antiphon.Tests -> bin-c2569-repair-final-service/ | final-guards | `/*/*/(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(TestLaneCategoryGuardTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | Final | all listed, 0 failed | 74 | 2 |
