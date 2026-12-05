# CARD-2248 standing Start during failed launch cleanup

Base `9187b163ad460880cb72ba5b93b95f4c77e39376`. Restart designation is server.

The interactive launch queue owns the session until workspace cleanup settles. A Start carrying a nonblank prompt or policy refresh note must receive a retryable conflict if it encounters ownership of the terminal session. The same conflict applies to explicit same-conversation Resume and Retry after repair when the session is Failed. The caller can submit the same request after the registration is released. The error path does not accept a generation or write a queue message. Preserve idempotent Start for live sessions, ordinary Start without launch input or explicit recovery intent, and promptless Resume of an operator-stopped generation while its revoked worker settles.

## Round 6 subtractive scope

Retain the Start ownership and retry fixes and the round 2 policy cleanup refusal
contract. A refused policy relaunch returns `pending: true` and keeps the stopped
generation's stamps. A later sweep or Refresh now can retry the delta without a
second kill once the gates clear. Restore master's queue predicate for both
running and stopped policy sessions. Every Pending row, including untouched input
or an interrupted automatic arm, blocks refresh until the row clears. The sweep
skips the session and Refresh now returns HTTP 409 `session_working`. CARD-2292
owns the queued-input exemption, submission-intent guard and automatic arm recovery
(historical V-9, V-11 through V-13 and R-7).

V-1 through V-6, V-8 and V-10 run at CP-34. The policy witness covers the retained
delta and verifies the restored queue gate on the stopped generation. V-7 and R-5
retain the earlier client and API contract evidence because this round keeps those
paths unchanged. R-1, R-2 and R-4 are source inspections. R-3 and R-6 use the named
guards at CP-35 and CP-36. Earlier selections and costs below are historical.
RC owns the broader impact rosters.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-34 | Round 6 | `tests/Antiphon.Tests -> bin-c2248-r6-integrations/` | start-and-policy-retry | `/*/Antiphon.Tests.Application/(AgentSessionLaunchFailureTests*)\\|(PolicyRefreshServiceTests*)\\|(StandingSessionSwitchConcurrencyTests*)/*` | V-1 through V-6, V-8, V-10 | all three classes execute, 0 failed | 166 | 14 |
| CP-35 | Round 6 | CP-34 (-NoBuild) | named-guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\\|(PlanCheckpointClassSelectionGuardTests*)\\|(LiveLaneGateScanInvariantTests*)\\|(LiveLaneInventoryInvariantTests*)/*` | R-3, R-6 | each guard class executes, 0 failed | 4 | 5 |
| CP-36 | Round 6 | `tests/Antiphon.Tests.Invariants -> bin-c2248-r6-invariants/` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3, R-6 | fixture cleanup invariant, 0 failed | 1 | 3 |

CP-34 shares one PostgreSQL fixture. CP-35 reuses the same source-qualified build
and CP-36 builds the server-free invariant project. The table bounds every
selection by class. Estimates retain the earlier provisional budgets. The retained
changes and the reverted queue behavior sit above OS-specific launch and terminal
I/O. The slice needs no separate native witness.

The [unbound controls](../mutations/2026-12-04-card-2248-unbound.md) give the
current SourceLanding Mutation scope. No new red witness is required for the
rollback to master's queue predicate.

### Ordinary verification

| ID | Acceptance | Evidence |
|---|---|---|
| V-1 | With a real failed launch committed and its PostgreSQL workspace release paused, Start with a prompt or policy refresh note, explicit same-conversation Resume, and Retry after repair must return 409 `standing_start_cleanup_pending` without changing the generation or queuing/typing input. | CP-1 reproduces the false success before the fix. CP-2 exercises the conflicts after the fix. |
| V-2 | Cleanup kills and disposes the failed generation, then releases its workspace reservation and launch registration. Resubmitting the same request advances the generation and yields exactly one complete multiline `UserPrompt` in its transcript. | CP-2 |
| V-3 | The existing interactive launch, readiness-enrichment retry, and commit-to-enqueue Stop/Resume behavior still passes. | CP-2 and CP-3 |
| R-1 | Trace the public Start endpoint and its error mapping, including same-conversation Resume, Retry continuity, Fresh, and direct recovery siblings. Check both launch ownership decisions in the interactive Start path. | Source inspection |
| R-2 | Check platform-dependent launch branches. | The change is to shared launch admission before any provider or OS-specific process launch. |
| R-3 | Run the `input-delivery-uncertainty`, `test-lane-category` and `test-fixture-cleanup` impact rows matched by the control-service and test-file changes. | CP-3, CP-4 |

### Performance budget

The witness reuses the launch failure class and its shared PostgreSQL fixture. A barrier in the existing journal write holds just the failed release, with a `finally` that releases it and joins the launch queue. The 10-second test budget matches the adjacent readiness retry witness. Estimates are provisional, based on the CARD-0311 S7 build and class budget and historical `AttentionServiceTests` rows of 70–84 seconds. CP-3 reuses CP-2's build. CP-4 builds the server-free invariant project. Checkpoint receipts record actual build, test and slot time. The whole Unit lane, derived readers and unmatched guards are nightly/rc. Every selected class is named in the table.

### Historical checkpoints (rounds 1–5)

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Witness | `tests/Antiphon.Tests -> bin-c2248-witness-repair/` | standing-start-red | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/Standing_start_preserves_the_retry_prompt_while_failed_launch_cleanup_owns_the_session` | V-1 | one failure at the expected conflict assertion on the test-only commit | 1 | 11 |
| CP-2 | Fix | `tests/Antiphon.Tests -> bin-c2248-compat/` | standing-start-green | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/*` | V-1, V-2, V-3 | direct class, 0 failed | 86 | 13 |
| CP-3 | Fix | CP-2 (-NoBuild) | input-delivery-and-lane-impact | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestLaneCategoryGuardTests*)/*` | R-3 | each listed class executes, 0 failed | 11 | 8 |
| CP-4 | Fix | `tests/Antiphon.Tests.Invariants -> bin-c2248-r2-invariant-c/` | fixture-cleanup-impact | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3 | fixture cleanup invariant, 0 failed | 1 | 3 |
| CP-5 | Repair witnesses | `tests/Antiphon.Tests -> bin-c2248-r2-red-b/` | repair-red | `/*/Antiphon.Tests.Application/StandingSessionSwitchConcurrencyTests/Recovery_in_the_commit_to_worker_gap_cannot_drop_the_accepted_prompt` | V-4 | one assertion failure | 1 | 11 |
| CP-6 | Repair witnesses | CP-5 (-NoBuild) | repair-red | `/*/Antiphon.Tests.Application/StandingSessionSwitchConcurrencyTests/Recovery_ownership_after_admission_refuses_the_prompt_before_accepting_a_generation` | V-4 | one assertion failure | 1 | 2 |
| CP-7 | Repair witnesses | CP-5 (-NoBuild) | repair-red | `/*/Antiphon.Tests.Application/PolicyRefreshServiceTests/Refresh_refused_by_launch_cleanup_retries_the_policy_delta_on_the_next_sweep` | V-5 | one assertion failure | 1 | 2 |
| CP-8 | Repair witnesses | CP-5 (-NoBuild) | repair-red | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/Codex_start_admitted_while_starting_refuses_prompt_when_failure_cleanup_still_owns_the_session` | V-6 | one assertion failure | 1 | 2 |
| CP-9 | Repair | `tests/Antiphon.Tests -> bin-c2248-r2-green-c/` | repair-green | `/*/Antiphon.Tests.Application/(AgentSessionLaunchFailureTests*)\|(PolicyRefreshServiceTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6 | each named class, 0 failed | 106 | 14 |
| CP-10 | Repair | n/a | repair-client | `scripts/antiphon test-client AgentBundleAttachments.test.tsx --reporter=verbose` | V-7 | pending-result witness executes, 0 failed | n/a | 3 |
| CP-11 | Repair | CP-9 (-NoBuild) | repair-impact | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)\|(TestLaneCategoryGuardTests*)/*` | R-3 | each named class, 0 failed | 10 | 7 |
| CP-12 | Repair contracts | n/a | client-bundle | `npm --prefix client run build` | R-5 | fresh client bundle | n/a | 3 |
| CP-13 | Repair contracts | `tests/Antiphon.E2E -> bin-c2248-r2-contracts/` | api-contracts | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-5 | all six API contract cases, 0 failed | 6 | 12 |
| CP-14 | Round 3 witnesses | `tests/Antiphon.Tests -> bin-c2248-r3-red/` | reservation-red | `/*/Antiphon.Tests.Application/StandingSessionSwitchConcurrencyTests/Recovery_registered_during_reservation_refuses_start_and_preserves_the_complete_retry_prompt` | V-8 | one failure at the expected conflict assertion | 1 | 11 |
| CP-15 | Round 3 witnesses | CP-14 (-NoBuild) | policy-queue-red | `/*/Antiphon.Tests.Application/PolicyRefreshServiceTests/Refresh_refused_by_launch_cleanup_retries_the_policy_delta_on_the_next_sweep` | V-9 | one failure at the retry assertion | 1 | 2 |
| CP-16 | Round 3 repair | `tests/Antiphon.Tests -> bin-c2248-r3-green/` | retry-classes | `/*/Antiphon.Tests.Application/(AgentSessionLaunchFailureTests*)\|(PolicyRefreshServiceTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | V-1 through V-6, V-8, V-9 | all three classes execute, 0 failed | 166 | 14 |
| CP-17 | Round 3 repair | CP-16 (-NoBuild) | named-guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)/*` | R-3, R-6 | all four classes execute, 0 failed | 4 | 5 |
| CP-18 | Round 3 repair | `tests/Antiphon.Tests.Invariants -> bin-c2248-r3-invariants/` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3, R-6 | fixture cleanup invariant, 0 failed | 1 | 3 |
| CP-19 | Round 3 repair | CP-16 (-NoBuild) | input-delivery-impact | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)/*` | R-3 | each listed class executes, 0 failed | 9 | 7 |
| CP-20 | Round 4 witnesses | `tests/Antiphon.Tests -> bin-c2248-r4-red/` | supervisor-resume-red | `/*/Antiphon.Tests.Application/StandingSessionSwitchConcurrencyTests/Supervisor_resuming_same_conversation_conflicts_with_preflighted_prompt_retry` | V-10 | one failure at the conflict assertion | 1 | 11 |
| CP-21 | Round 4 witnesses | CP-20 (-NoBuild) | policy-submission-red | `/*/Antiphon.Tests.Application/PolicyRefreshServiceTests/Stopped_policy_refresh_blocks_pending_remote_control_submission` | V-11 | sweep and manual cases fail at the refusal assertions | 2 | 2 |
| CP-22 | Round 4 repairs | `tests/Antiphon.Tests -> bin-c2248-r4-green/` | retry-classes | `/*/Antiphon.Tests.Application/(AgentSessionLaunchFailureTests*)\|(PolicyRefreshServiceTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | V-1 through V-6, V-8 through V-11 | each class executes, 0 failed | 169 | 14 |
| CP-23 | Round 4 repairs | CP-22 (-NoBuild) | named-guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)/*` | R-3, R-6 | each class executes, 0 failed | 4 | 5 |
| CP-24 | Round 4 repairs | `tests/Antiphon.Tests.Invariants -> bin-c2248-r4-invariants/` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3, R-6 | fixture cleanup invariant, 0 failed | 1 | 3 |
| CP-25 | Round 4 repairs | CP-22 (-NoBuild) | input-delivery-impact | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)/*` | R-3 | each class executes, 0 failed | 9 | 7 |
| CP-26 | Round 5 witness | `tests/Antiphon.Tests -> bin-c2248-r5-red/` | interrupted-arm-red | `/*/Antiphon.Tests.Application/PolicyRefreshServiceTests/Policy_refresh_releases_interrupted_remote_control_arm_after_generation_ends` | V-12 | stopped refresh is refused and supervisor boot cancels the interrupted arm | 2 | 11 |
| CP-27 | Round 5 repair | `tests/Antiphon.Tests -> bin-c2248-r5-green/` | arm-and-standing-integrations | `/*/Antiphon.Tests.Application/(AgentSessionLaunchFailureTests*)\|(PolicyRefreshServiceTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(RemoteControlMaintenanceQueueTests*)\|(RemoteControlRecoveryTests*)\|(RemoteControlRecoveryPtyIntegrationTests*)/*` | V-1 through V-6, V-8 through V-13 | six classes execute, 0 failed | 172 | 14 |
| CP-28 | Round 5 repair | CP-27 (-NoBuild) | named-guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneGateScanInvariantTests*)\|(LiveLaneInventoryInvariantTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3, R-6 | six classes execute, 0 failed | 6 | 5 |
| CP-29 | Round 5 repair | `tests/Antiphon.Tests.Invariants -> bin-c2248-r5-invariants/` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3, R-6 | fixture cleanup invariant, 0 failed | 1 | 3 |
| CP-30 | Round 5 repair | CP-27 (-NoBuild) | delivery-impact | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AttentionServiceTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PhoneHomeOutageMentionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionQueueAbandonTests*)\|(CodexBootPointerCanaryTests*)/*` | R-3, R-7 | ten classes execute, 0 failed | 10 | 8 |
| CP-31 | Round 5 repair | `tests/Antiphon.E2E -> bin-c2248-r5-contracts/` | contracts-impact | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-5 | six API contracts, 0 failed | 6 | 12 |
| CP-32 | Round 5 repair | `tests/Antiphon.Server.Persistence.Tests -> bin-c2248-r5-model/` | persistence-impact | `/*/Antiphon.Tests.Migrations/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-7 | two classes execute, 0 failed | 2 | 8 |
| CP-33 | Round 5 repair | CP-31 (-NoBuild) | windows-delivery-impact | `/*/Antiphon.E2E/AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4` | R-7 | Windows only, both crash cuts execute, 0 failed | 2 | 5 |

### Pending positive control

PC-1, pending SourceLanding Mutation. Restore the idempotent return for prompt-bearing requests in the early terminal-owner check. The exact CP-1 method must fail because Start completes successfully while cleanup still owns the session. Restore the guard and require that same method to pass. This plan is unbound to a landed SHA.

## Round 2 repair

Review `e057a02b` reviewed `45dcae050cbe4ab2003c328cbc04e30dbdf370b0`. The full task base remains unchanged. CP-1 through CP-3 record the original round's selections. CP-9 reruns the CP-1 method and the CP-2 class on the repair tip. CP-9 and CP-11 cover the matched delivery and category impact roster without repeating StandingSessionSwitchConcurrencyTests. CP-4 covers the matched fixture cleanup invariant.

| ID | Acceptance | Evidence |
|---|---|---|
| V-4 | Recovery cannot claim the committed generation ahead of its prompt-bearing Start worker. If recovery already owns admission, Start returns the retryable conflict and leaves the source generation intact. | CP-5, CP-6 and CP-9 |
| V-5 | A policy relaunch refused by cleanup exposes a pending result. The next sweep or manual refresh can retry the stopped policy generation and deliver the delta once. | CP-7, CP-9 and V-7 |
| V-6 | A Codex Start that observes Starting during admission and Failed at reservation returns the cleanup conflict while the failed worker holds its registration. | CP-8 and CP-9 |
| V-7 | Refresh now displays the pending outcome and remains available while the stopped generation has policy drift. | CP-10 |
| R-4 | Inspect queue ownership through transaction commit, conditional release on errors, current-generation and stop checks, and durable policy-stop eligibility. | Source inspection |
| R-5 | Check the contract impact row matched by the server DTO and client API changes. | CP-12 and CP-13 |

The four witness rows reuse one cold integration build. CP-9 builds once and selects the three directly changed integration classes, including the existing switch and delivery assertions. CP-11 reuses that build for matched impact classes. The contract checkpoint uses one isolated app fixture for its shared scenarios and a separate owned host for the pipeline configuration case. Every filter names bounded classes or methods.

PC-2, pending SourceLanding Mutation. Let the prompt-bearing worker register only after publishing its generation. `Recovery_in_the_commit_to_worker_gap_cannot_drop_the_accepted_prompt` must fail at the accepted-generation assertion. Independently, discard any refused claim and commit anyway. `Recovery_ownership_after_admission_refuses_the_prompt_before_accepting_a_generation` must fail at the retryable-conflict assertion.

PC-3, pending SourceLanding Mutation. Filter out stopped policy generations from the sweep. `Refresh_refused_by_launch_cleanup_retries_the_policy_delta_on_the_next_sweep` must fail at the retry assertion. Independently, drop the pending result while preserving retry. The same method must fail its pending-outcome assertion.

PC-4, pending SourceLanding Mutation. Restrict the reservation cleanup refusal to providers with a native resume target. `Codex_start_admitted_while_starting_refuses_prompt_when_failure_cleanup_still_owns_the_session` must fail at the cleanup conflict code.

## Round 3 repair

Review `301910bf` reviewed `03793cca9ac37fcef9c73704b18a9ee2bc76c7fc`. CP-14 and CP-15 cover the two new failures. CP-16 repeats the complete CP-9 selection with the new reservation witness. CP-17 and CP-18 cover the explicitly named round 3 guards. CP-19 covers the remaining matched delivery classes. The original red rows retain their historical source and outcomes.

| ID | Acceptance | Evidence |
|---|---|---|
| V-8 | Recovery registration during reservation makes Start return 409 with the cleanup code. The stopped generation and queue stay intact. Resubmitting after release advances the same conversation and delivers one complete multiline transcript prompt. | CP-14, CP-16 |
| V-9 | The stopped policy generation resumes with never-attempted WhenIdle input queued. Attempted input still blocks the sweep and Refresh now. The relaunch kills once in total and delivers both complete transcript prompts, including the specific changed-file delta. | CP-15, CP-16 |
| R-6 | Review the shared reservation and policy gates and run the named category, fixture, plan selection and live-lane guard classes. | Source inspection, CP-17, CP-18 |

The two red witnesses reuse one integration build and the existing PostgreSQL fixture. The three green integration classes, four Antiphon.Tests guards and nine input-delivery impact classes share one build. The server-free fixture guard uses its own project. All execution rows bound their filters by method or class.

## Round 4 repair

Review `50fa20d7` reviewed `196108263b4f1f934a36509630069ee635f35598`. CP-20 and CP-21 isolate the new witnesses on the pre-fix source. CP-22 preserves the CP-16 selection and includes the three new cases. CP-23 through CP-25 refresh the named guards and matched input-delivery impact. Earlier receipts retain their original execution source and outcome.

| ID | Acceptance | Evidence |
|---|---|---|
| V-10 | A prompt-bearing Start overtaken by a promptless supervisor resume returns a retryable 409. The winner retains its generation and receives no retry text. A Start that first observes the live session remains idempotent. After Stop, resubmission delivers one complete multiline transcript prompt. | CP-20, CP-22 |
| V-11 | The sweep skips and forced Refresh now returns 409 for a stopped policy generation with a Pending automatic arm whose submission began before its outcome was saved. The generation and maintenance row remain intact. | CP-21, CP-22 |

The red witnesses share one build. The integration and named guard rows reuse one green build. The fixture cleanup guard uses the server-free invariant project. Each database-backed test run uses the shared PostgreSQL fixture. All selections bound their classes and methods. Both repairs run before OS-specific launch or terminal I/O.

## Round 5 repair

Review `a6ba5b4f` reviewed `9219a451e1bae8b91668d9591ce06a7b56bc0bef`. CP-1 through CP-25 describe historical executions and selections. CP-26 binds the new red witnesses to the pre-fix source. CP-27 through CP-33 select current integration classes, named invariants and matching impact rows. CP-33 is the Windows-only selection in the delivery impact table. The class runs share the PostgreSQL fixture per host process. CP-28 and CP-30 reuse CP-27's build. CP-33 reuses CP-31's build when run on Windows. The estimates are provisional. The test and build receipts record actual costs.

| ID | Acceptance | Evidence |
|---|---|---|
| V-12 | A stopped or superseded automatic arm with committed submission intent closes its maintenance slot with an uncertain verdict. The supervisor keeps the conversation, and the next policy refresh delivers exactly one complete policy prompt. A superseded row written by the previous executor also releases the guard. No path replays the arm. | CP-26, CP-27 |
| V-13 | The sweep skips and Refresh now returns 409 while the current running generation's submission is active. Trying the same request after the executor stops cannot write the command again in that generation. This replaces V-11's historical expectation for a stopped generation. | CP-27 |
| R-7 | Inspect queue lock ownership, conditional generation reconciliation, boot cleanup and the refresh gate. Verify the matched ordinary delivery, Codex pointer, Windows crash-cut and persistence model cases. | Source inspection, CP-27, CP-30, CP-32, CP-33 |

The repair is shared queue state and policy admission. The OS-specific runner factories, bridge probes and terminal write branches retain their existing selection inputs.
