# CARD-2561 Final repair after Review 6a5f3c57

Follow .antiphon/task-397424dd-plan.md for V-1, V-2, V-3 and R-1. Split its API filter between the original six readiness cases with both C2110 recovery tests and the six existing deck cases with the new writer and route tests. Keep the two client files together. S1 is the pre-fix witness group. S2 verifies the fixes and adds the whole shared class and Final profile rows. PC-1 through PC-4 and their variants stay pending for SourceLanding Mutation.

F1 checks complete simple output and recovery isolation. F2 checks that a same-head recheck withholds current IDs and offers retry while preserving historical reads. F3 checks that no model call, story, version or cost change can precede readiness and publish can still succeed. F4 checks the pinned route before the successor starts. F5 checks navigation, retry and late success.

## Performance budget

Provisional estimates use Review 6a5f3c57 (two builds at 395 and 496 seconds, full class test wall 342 seconds). Share the API build in each group, the existing class host and Postgres fixture in each process. No new per-test child processes, sleeps or increased timeouts. Allow 8 minutes for compilation, 2 for a small API selection, 7 for the class and 5 for client installation, checks and Vitest. Record both groups in .antiphon/checkpoints with reports, TRX and command logs. Report slot admission separately.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c24a9-red/` | red | `/*/*/ReviewEndToEndApiTests/(C2561_*)\|(C2110_S1_pg_Expired_lease_resumes_from_committed_Verify_and_posts_once*)\|(C2110_S1_pg_Exception_after_Verify_commit_marks_the_run_failed_outside_the_poll*)` | F1 F2 V-1 V-2 R-1 | recovery, output and list failures | 8 | 10 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c24a9-red/` | red | `/*/*/ReviewEndToEndApiTests/(C2561Repair_*)\|(C217_Deck_*)\|(C218_*)\|(C218i_Deck_*)\|(C219_Reviewer_*)` | F3 F4 R-1 | slide, auto and simple-route failures | 12 | 2 |
| CP-3 | S1 | n/a | red-client | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx` | F2 F5 V-3 | implicit history and switching failures | n/a | 5 |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c24a9-final/` | green | `/*/*/ReviewEndToEndApiTests/(C2561_*)\|(C2110_S1_pg_Expired_lease_resumes_from_committed_Verify_and_posts_once*)\|(C2110_S1_pg_Exception_after_Verify_commit_marks_the_run_failed_outside_the_poll*)` | F1 F2 V-1 V-2 R-1 | 8 passed | 8 | 10 |
| CP-5 | S2 | `tests/Antiphon.Tests -> bin-c24a9-final/` | green | `/*/*/ReviewEndToEndApiTests/(C2561Repair_*)\|(C217_Deck_*)\|(C218_*)\|(C218i_Deck_*)\|(C219_Reviewer_*)` | F3 F4 R-1 | 12 passed | 12 | 2 |
| CP-6 | S2 | n/a | green-client | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx` | F2 F5 V-3 | 15 passed | n/a | 5 |
| CP-7 | S2 | `tests/Antiphon.Tests -> bin-c24a9-final/` | green | `/*/*/ReviewEndToEndApiTests/*` | F1-F4 full affected class | all passed | 231 | 7 |
| CP-8 | S2 | `tests/Antiphon.Tests -> bin-c24a9-final/` | green | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(RunnerBranchContractDocumentationTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)/*` | Final guards and API documentation readers | all passed | 97 | 2 |
| CP-9 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c24a9-final-invariants/` | invariants | `/*/*/(BlockedTaskParkProjectionTests*)\|(PipelineDefinitionDocumentationTests*)\|(StandingPipelinePolicyDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | fixture cleanup and impacted invariants | all passed | 15 | 1 |
| CP-10 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c24a9-final-review/` | review | `/*/*/(ReviewDeckGenerationTests*)\|(ReviewDeckKindsTests*)\|(ReviewDeckTests*)\|(ReviewSummaryLayoutTests*)/*` | affected deck classes | all passed | 20 | 2 |
