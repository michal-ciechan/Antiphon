# CARD-2561 final repairs after Review 8df038bf

Retain V-1 and V-2 (input readiness, refusal, writes and cache), V-3 (retry on tab and standalone) and R-1 (existing deck behavior and deliberate skips) from .antiphon/task-397424dd-plan.md. Retain the prior repair coverage from .antiphon/task-c24a9bf8-plan.md. S1 combines the three pre-fix test commits. S2 runs the fixes, including the full affected API class. PC-1 through PC-4 and all variants remain pending for SourceLanding Mutation.

F2 advances an open tab through the round mutation and holds the list response before checking refusal, retry and explicit history. F3 switches the persisted graph at the same head and checks both writers before and after current decisions, plus a legacy outline without a revision. F4 checks completed bypass, required and pending downstream outcomes.

## Performance budget

Provisional estimates from Review 8df038bf on Linux. Split the previous long run by stage. Allow 8 minutes for the shared API build, 2 per focused filter, 7 for the full class (previously 331 s), 5 for client install, checks and Vitest. Reuse the class host and PostgreSQL fixture in each process. No added per-case processes or timeout changes. Retain TRX, client logs, build and phase timings and separate slot admission in .antiphon/checkpoints for both groups.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-718f-red/` | red | `/*/*/ReviewEndToEndApiTests/C2561Round_*` | F3 F4 | both writers, legacy and bypass fail | 6 | 10 |
| CP-2 | S1 | n/a | red-client | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx DeckView.open.test.tsx` | F2 V-3 | mounted recheck fails | n/a | 5 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-718f-final/` | green | `/*/*/ReviewEndToEndApiTests/(C2561_*)\|(C2110_S1_pg_Expired_lease_resumes_from_committed_Verify_and_posts_once*)\|(C2110_S1_pg_Exception_after_Verify_commit_marks_the_run_failed_outside_the_poll*)\|(C2561Repair_*)\|(C217_Deck_*)\|(C218_*)\|(C218i_Deck_*)\|(C219_Reviewer_*)\|(C2561Round_*)` | F2-F4 V-1 V-2 R-1 and recovery | all passed | 26 | 10 |
| CP-4 | S2 | n/a | green-client | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx DeckView.open.test.tsx` | F2 V-3 and adjacent deck readers | all passed | n/a | 5 |
| CP-5 | S2 | `tests/Antiphon.Tests -> bin-718f-final/` | green | `/*/*/ReviewEndToEndApiTests/*` | F1-F4 full affected class | all passed | 237 | 7 |
| CP-6 | S2 | `tests/Antiphon.Tests -> bin-718f-final/` | green | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(RunnerBranchContractDocumentationTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)/*` | Final guards and API documentation readers | all passed | 97 | 2 |
| CP-7 | S2 | `tests/Antiphon.Tests.Invariants -> bin-718f-final-invariants/` | invariants | `/*/*/(BlockedTaskParkProjectionTests*)\|(PipelineDefinitionDocumentationTests*)\|(StandingPipelinePolicyDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | fixture cleanup and impacted invariants | all passed | 16 | 1 |
| CP-8 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-718f-final-review/` | review | `/*/*/(ReviewDeckEvalTests*)\|(ReviewDeckGenerationTests*)\|(ReviewDeckKindsTests*)\|(ReviewDeckTests*)\|(ReviewSummaryLayoutTests*)/*` | affected deck classes and model readers | all passed | 30 | 2 |
