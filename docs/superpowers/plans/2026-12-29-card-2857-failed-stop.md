# CARD-2857 Stop a failed session and release an idle delegate

Code afbfd7cf starts at `c20824aaa2c215ca6d79f02d431a95eedb8ae78b`. The card and the Code brief supply the acceptance cases. There is no separate TestDesign or PC list.

## Verification

- V-1 requests a stop of a Failed desktop session through both stop APIs. Inspect the durable warning, run reconciliation against a healthy listing, and retry in fresh scopes. Refuse unsupported runners, crossed exit replies and replacement generations. Preserve the failure and original end.
- V-2 models the state left by a deadline one second after TurnEnd. With no settlement report, qualify the idle remote Worktree seat by the next sweep after two stable minutes. Retain it on changed generation, draft, Working or crossed reply. Never force release or change the Failed task.
- R-1 checks first stops, terminal preservation, re-adoption without a stop request, generation retry, the pool janitor and slot job. The stop row selects the applicable methods of AgentSessionServiceIntegrationTests. Its unrelated raw ConPTY launch requires Windows. No OS branch changes.
- R-2 covers matched impact globs, the required policy, mechanical, platform and layering guards, analyzer build, evidence diff and merge-tree.
- R-3 traces the two failures at release 746d22b4e9 and task base, including the launch, queue action, seat owners and runner signal boundary. No production process is targeted.

## Cost

Both fixtures use one session in an isolated PostgreSQL schema cloned from the shared template. No new test starts a child process on either OS. Advance the fake clocks and script runner responses in process. Keep the existing class scheduling for the other cases. Share one build per project in each source group. The main cold graph budget is ten minutes. Use analyzers for green.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | stop-before | `/*/*/AgentSessionServiceIntegrationTests/C2857_*` | V-1 | before fix | 4 | 10 |
| CP-2 | red | tests/Antiphon.Server.RunnerCapacity.Tests | seat-before | `/*/*/GhostSeatReleaseTests/C2857_*` | V-2 | before fix | 5 | 5 |
| CP-3 | green | tests/Antiphon.Tests | stop | `/*/*/AgentSessionServiceIntegrationTests/(C2857_*)\|(C2834_*)\|(C2438_*)\|(C691_*)\|(a_kill_*)\|(AgentSessionService_kill_*)\|(AgentSessionService_first_delta_*)\|(AgentSessionService_turn_completion_*)` | V-1, R-1 | pass | 18 | 10 |
| CP-4 | green | CP-3 | reconciliation | `/*/*/SessionReconciliationServiceTests/*` | R-1 | pass | 1 | 5 |
| CP-5 | green | tests/Antiphon.Server.RunnerCapacity.Tests | seat | `/*/*/(GhostSeatReleaseTests*)\|(RunnerSlotReconcileJobUnitTests*)\|(RunnerSlotServiceUnitTests*)/*` | V-2, R-1 | pass | 7 | 6 |
| CP-6 | green | tests/Antiphon.Server.Persistence.Tests | store | `/*/*/(Phase9RunnerSlotStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-1, R-2 | pass | 3 | 5 |
| CP-7 | green | CP-3 | dispatcher | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)/*` | R-2 | pass | 3 | 5 |
| CP-8 | green | tests/Antiphon.Tests.Invariants | harness | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | pass | 1 | 3 |
| CP-9 | green | CP-3 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | pass | 9 | 5 |
| CP-10 | green | tests/Antiphon.Server.PhoneHome.Tests | remote | `/*/*/PhoneHomeDeferredKillTests/*` | R-1 | pass | 1 | 5 |
| CP-11 | red | tests/Antiphon.Tests | launch-before | `/*/*/AgentSessionLaunchFailureTests/C2857_*` | V-1 | before fix | 3 | 5 |
| CP-12 | green | CP-3 | launch | `/*/*/AgentSessionLaunchFailureTests/(C2857_*)\|(Card_effort_*)\|(Card_launch_failure_*)\|(Card_work_prompt_*)\|(Codex_prompt_failure_*)\|(Interactive_launch_failure_*)\|(Killing_an_already_reaped_*)` | V-1, R-1 | pass | 9 | 5 |
| CP-13 | green | CP-3 | budgets | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | pass | 14 | 5 |
| CP-14 | repair-red | tests/Antiphon.Server.RunnerCapacity.Tests | incident-before | `/*/*/GhostSeatReleaseTests/(C2857_*)\|(Held_attention_*)` | V-2 | before repair | 26 | 6 |
| CP-15 | repair-red | tests/Antiphon.Server.TaskParking.Tests | wording-before | `/*/*/AgentTaskOverdueDeadlineTests/a_task_past_its_role_ceiling_is_failed_with_the_clock_and_the_phase_named` | V-2 | before repair | 1 | 5 |
| CP-16 | repair-red | tests/Antiphon.Tests | retry-before | `/*/*/AgentSessionServiceIntegrationTests/C2857_*` | V-1 | before repair | 4 | 10 |
| CP-17 | green | tests/Antiphon.Server.TaskParking.Tests | wording | `/*/*/AgentTaskOverdueDeadlineTests/a_task_past_its_role_ceiling_is_failed_with_the_clock_and_the_phase_named` | V-2 | pass | 1 | 5 |
| CP-18 | green | CP-3 | delivery | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-2 | pass | 3 | 5 |
| CP-19 | green | tests/Antiphon.Server.LandDelivery.Tests | notices | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | pass | 8 | 5 |
| CP-20 | green | tests/Antiphon.Server.ReceiptScan.Tests | receipts | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 5 |
| CP-21 | green | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | R-2 | pass | 1 | 5 |

### Round 1 repair

CP-1, CP-2 and CP-11 describe the original pre-fix source. At the reviewed tip, CP-14 to CP-16 reproduce the repair findings. V-1 also checks that an immediate scan observes the desktop stop retry deadline. V-2 includes the answered Blocked report and subsequent ceiling of d48eb581, receipts for a failed report, pending supervision notices, the review's seat holds and a single caller line through the delivery outbox. CP-3 and CP-5 include the repaired cases. CP-17 checks the failure text. CP-18 through CP-21 cover the land-notification impact of editing AgentTaskDispatcher.cs. The same isolated template, fake clock and runner apply. The caller queue is exercised in process.
