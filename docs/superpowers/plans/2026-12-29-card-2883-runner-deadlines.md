# CARD-2883 Runner deadlines

Code d4a4d88e starts at 868302ae6a340c6d6cbb6f7b9d819017445738a1. The card, brief and review d69fb69b question 3 supply acceptance. There is no separate PC list.

## Verification

- V-1 exercises three owners with the first HTTP List silent. Record elapsed scan time. Both healthy owners must close their missing sessions and the first keeps its own.
- V-2 tests a refresh deadline after a confirmed absence, an HTTP fault, remote recheck failure, a phone-home request timeout and recovery on the next scan. No speculative exit, no further probe for a silent owner.
- V-3 stops the caller during a runner request. Require cancellation and no later owner visit.
- V-4 defers unavailable delivery, pool and pending slot decisions and skips an unacknowledged idle retirement. Confirm a second owner is reached. A timeout during a stop cannot justify a replacement or a successful kill stamp.
- V-5 keeps remote prompt and stranded queue watchdog work moving during a local outage. Destructive live-list queries must still propagate uncertainty.
- R-1 retains owner, lock, generation, re-adoption, cancellation and seat evidence behavior. Audit loop callers and record the decisions in the report.
- R-2 runs the requested guard batch, matched impact rows, analyzer builds, evidence diff and merge tree. No OS branch change.

Two red groups (the second covers secondary probes) and one green group, sharing each project's native output. Use the existing in-process fixtures, isolated database schemas and a scripted WebSocket. Each of the two follow-up groups shares one Antiphon.Tests build. Both stop cases reuse the existing database and in-process stoppers. Only the HTTP list measurement needs the default three-second deadline. Estimates include builds and are provisional on the shared host.

CP-4 through CP-7 rerun the red cases with their classes. CP-8 through CP-17 and CP-19 through CP-25 include the guards, matched impact rows and adjacent classes. Follow-up CP-26 through CP-29 isolate two stop calls in the dispatcher. Use the affected C2756 methods plus the statement budgets in the 381-case recovery class, whose full cost exceeds 30 minutes. The Windows-only impact method `AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4` needs the native Windows host and is reported separately.

### Repair 6f715c85

Review d7f460a6 adds D-1 (an unanswered inventory keeps the nudge open) and D-2 (unknown sessions use the runner's missing-session result). V-2 now distinguishes an inventory failure, which ends the owner's pass, from one Get or launch cancellation deadline. Continue after the first, stop after the second, and rotate the next pass. V-4 includes a caller note and attention after the delivery grace for a silent local launch, and accurate wording after three unconfirmed stop attempts. V-6 requires the poll tick to preserve claims and dispatch another board. CP-30 through CP-36 exercise these before the repair. Original red groups are historical.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | before | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(AgentSessionRuntimeBoundedReadTests*)\|(AgentTaskDeliveryWatchdogTests*)\|(PoolDelegateReleaseUnitTests*)\|(RunnerRetireServiceUnitTests*)/C2883_*` | V-2, V-4, V-5 | before fix | 7 | 10 |
| CP-2 | red | tests/Antiphon.Server.PhoneHome.Tests | before-owners | `/*/*/(PhoneHomeReconciliationTests*)\|(PhoneHomeStrandedQueueTests*)/C2883_*` | V-1, V-2, V-3, V-5 | before fix | 5 | 4 |
| CP-3 | red | tests/Antiphon.Server.RunnerCapacity.Tests | before-slots | `/*/*/RunnerSlotServiceUnitTests/C2883_*` | V-4 | before fix | 2 | 3 |
| CP-4 | green | tests/Antiphon.Tests | sessions | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(SessionReconciliationServiceTests*)\|(AgentSessionRuntimeBoundedReadTests*)\|(WatchdogServiceTests*)\|(PoolDelegateReleaseUnitTests*)\|(RunnerRetireServiceUnitTests*)/*` | V-2, V-3, V-4, V-5, R-1 | pass | 6 | 12 |
| CP-5 | green | CP-4 | delivery | `/*/*/AgentTaskDeliveryWatchdogTests/*` | V-4 | pass | 1 | 5 |
| CP-6 | green | tests/Antiphon.Server.PhoneHome.Tests | owners | `/*/*/(PhoneHomeReconciliationTests*)\|(PhoneHomeStrandedQueueTests*)\|(PhoneHomeOutageMentionTests*)/*` | V-1, V-2, V-3, V-5 | pass | 6 | 5 |
| CP-7 | green | tests/Antiphon.Server.RunnerCapacity.Tests | slots | `/*/*/(RunnerSlotServiceUnitTests*)\|(SeatOccupancySamplerTests*)/*` | V-4, R-1 | pass | 3 | 3 |
| CP-8 | green | CP-4 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | pass | 9 | 4 |
| CP-9 | green | CP-4 | dispatch | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-2 | pass | 5 | 7 |
| CP-10 | green | CP-4 | statements | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | pass | 14 | 3 |
| CP-11 | green | tests/Antiphon.Tests.Invariants | fixtures | `/*/*/(TestFixtureCleanupGuardTests*)\|(DelegationHarnessCensusTests*)/*` | R-2 | pass | 2 | 3 |
| CP-12 | green | tests/Antiphon.Server.LandDelivery.Tests | notice | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | pass | 4 | 4 |
| CP-13 | green | CP-12 | receipts | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)/*` | R-2 | pass | 4 | 4 |
| CP-14 | green | CP-12 | watermark | `/*/*/AgentTaskLandReceiptWatermarkTests/*` | R-2 | pass | 1 | 2 |
| CP-15 | green | tests/Antiphon.Server.Expectations.Tests | debt | `/*/*/(ExpectationDebtTests*)\|(ExpectationDirectDeliveryTests*)/*` | R-2 | pass | 2 | 3 |
| CP-16 | green | tests/Antiphon.Server.ReceiptScan.Tests | receipt-cache | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 3 |
| CP-17 | green | CP-4 | pointer | `/*/*/CodexBootPointerCanaryTests/*` | R-2 | pass | 1 | 3 |
| CP-18 | probes | tests/Antiphon.Tests | before-probes | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(PoolDelegateReleaseUnitTests*)/C2883_Secondary_*` | V-2, V-4 | before fix | 2 | 5 |
| CP-19 | green | CP-4 | input | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | R-2 | pass | 5 | 5 |
| CP-20 | green | tests/Antiphon.Server.Quotas.Tests | usage | `/*/*/SubscriptionUsageMonitorTests/*` | R-2 | pass | 1 | 4 |
| CP-21 | green | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/AttentionServiceTests/*` | R-2 | pass | 1 | 4 |
| CP-22 | green | tests/Antiphon.Server.SessionQueue.Tests | queue | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-2 | pass | 1 | 4 |
| CP-23 | green | tests/Antiphon.Server.Hosting.Tests | abandon | `/*/*/SessionQueueAbandonTests/*` | R-2 | pass | 1 | 4 |
| CP-24 | green | tests/Antiphon.Server.StandingSessions.Tests | switch | `/*/*/StandingSessionSwitchConcurrencyTests/*` | R-2 | pass | 1 | 4 |
| CP-25 | green | tests/Antiphon.Server.DispatchConcurrency.Tests | pooled | `/*/*/DispatchConcurrencyDispatchTests/*` | R-2 | pass | 1 | 4 |
| CP-26 | stops | tests/Antiphon.Tests | cleanup-red | `/*/*/AgentTaskDeliveryWatchdogTests/C2883_An_unanswered_cleanup*` | V-4 | before fix | 1 | 6 |
| CP-27 | stops | CP-26 | generation-red | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_Never_replace_unproven_dispatch` | V-4 | before fix | 12 | 3 |
| CP-28 | cleanup | tests/Antiphon.Tests | delivery-stops | `/*/*/AgentTaskDeliveryWatchdogTests/*` | V-4, R-1 | pass | 95 | 8 |
| CP-29 | cleanup | CP-28 | generation-stops | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C2756_*)\|(C1149_C1150_Statement_budgets*)` | V-4, R-1, R-2 | pass | 26 | 5 |
| CP-30 | repair-red | tests/Antiphon.Server.Expectations.Tests | nudge-red | `/*/*/ExpectationDirectDeliveryTests/C2883_Repair_*` | D-1 | before fix | 1 | 4 |
| CP-31 | repair-red | tests/Antiphon.Server.Orchestrator.Tests | poll-red | `/*/*/OrchestratorServiceIntegrationTests/C2883_Repair_*` | V-6 | before fix | 1 | 4 |
| CP-32 | repair-red | tests/Antiphon.Server.PhoneHome.Tests | cancel-red | `/*/*/PhoneHomeReconciliationTests/C2883_*` | V-2 | before fix | 5 | 4 |
| CP-33 | repair-red | tests/Antiphon.Tests | pickup-red | `/*/*/GitHubReviewPickupAdmissionTests/RecoveryDeliversOriginalTaskOnce` | D-2 | before fix | 1 | 8 |
| CP-34 | repair-red | CP-33 | get-red | `/*/*/SessionReconciliationExitEvidenceTests/C2883_*` | V-2 | before fix | 5 | 3 |
| CP-35 | repair-red | CP-33 | launch-red | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2883_Repair_*` | V-4 | before fix | 2 | 3 |
| CP-36 | repair-red | CP-33 | incident-red | `/*/*/AgentTaskPoolTests/the_janitor_keeps_the_row_when_the_kill_did_not_take` | V-4 | before fix | 2 | 3 |
