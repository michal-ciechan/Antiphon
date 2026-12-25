# CARD-2561 deck availability after a simple change

This is the closed selection for Code 41a65936. The three earlier task plans in `.antiphon/` record the original design and historical checkpoint groups. The new subject carries their behavior forward. Keep the API row focused on deck readiness, its two recovery cases and the affected single-PR deck cases. Use the current base's impact selection for the other deck tests, contract readers and Final guards.

A completed or skipped step with no matching edge ends the known route. Preserve decisions already reached and the bypass of decisions outside that route. An unresolved choice still needs every decision reachable through it. The witnesses use the production executor, the default workflow and the manual round endpoint.

- V-1 covers intake refusal, retry, cache eligibility, historical reads and the same-head recheck.
- V-2 covers each missing, unfinished or empty decision, generate, rebuild, automatic writes and both slide writers.
- V-3 covers retry and selection on the mounted tab and standalone page, including delayed responses.
- R-1 covers simple changes, including a dry run stopped at human approval and an outline created before a superseded checks wait. Verify list and cache identity, both historical writers and the pending choice. Keep slide prompt budgets and coverage intact.
- PC-1 through PC-4 and all variants from `.antiphon/task-397424dd-plan.md` remain pending for SourceLanding Mutation.

## Performance budget

Provisional estimates for CARD-2561 use Review 165c5b32 and the preceding API builds. Allow eight minutes for the shared API build and two for its HTTP selection, two for slide tests and guards, five for client installation, typecheck, scoped lint and Vitest, one for file checks and two for the review project. Share the class host and PostgreSQL fixture, with distinct PRs and heads per case. No new child processes per test or changes to timeouts. Collect both groups' timings, TRX, command and build logs in `.antiphon/checkpoints/`. Separate admission from execution.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-41a6-red2/` | red | `/*/*/ReviewEndToEndApiTests/C2561Availability_*` | F3 F4 R-1 | dry run, reuse and both writers fail | 4 | 10 |
| CP-2 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-41a6-red2/` | red | `/*/*/ReviewDeckSlideTests/*` | R-1 integration with effective prompt and coverage | check fixture readiness | 3 | 2 |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-41a6-green-rw-cp-3/` | green | `/*/*/ReviewEndToEndApiTests/(C2561_*)|(C2110_S1_pg_Expired_lease_resumes_from_committed_Verify_and_posts_once*)|(C2110_S1_pg_Exception_after_Verify_commit_marks_the_run_failed_outside_the_poll*)|(C2561Repair_*)|(C217_Deck_*)|(C218_*)|(C218i_Deck_*)|(C219_Reviewer_*)|(C2561Round_*)|(C2561Availability_*)` | F2-F4 V-1 V-2 R-1 and recovery | all passed | 30 | 10 |
| CP-4 | S2 | n/a | green-client | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx DeckView.open.test.tsx` | F2 V-3 and adjacent deck readers | all passed | n/a | 5 |
| CP-5 | S2 | `tests/Antiphon.Tests -> bin-41a6-green/` | green | `/*/*/(ReviewDeckSlideTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(RunnerBranchContractDocumentationTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)/*` | Slide integration, Final guards and API documentation readers | all passed | 100 | 2 |
| CP-6 | S2 | `tests/Antiphon.Tests.Invariants -> bin-41a6-green-invariants/` | invariants | `/*/*/(BlockedTaskParkProjectionTests*)\|(PipelineDefinitionDocumentationTests*)\|(StandingPipelinePolicyDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | fixture cleanup and impacted invariants | all passed | 16 | 1 |
| CP-7 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-41a6-green-review/` | review | `/*/*/(ReviewDeckDiffTests*)\|(ReviewPeopleDisplayTests*)\|(ReviewDeckEvalTests*)\|(ReviewDeckGenerationTests*)\|(ReviewDeckKindsTests*)\|(ReviewDeckTests*)\|(ReviewSummaryLayoutTests*)/*` | affected deck classes and model readers | all passed | 47 | 2 |
