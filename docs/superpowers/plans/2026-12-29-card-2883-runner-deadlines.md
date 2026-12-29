# CARD-2883 Runner deadlines

Code d4a4d88e starts at 868302ae6a340c6d6cbb6f7b9d819017445738a1. The card, brief and review d69fb69b question 3 supply acceptance. There is no separate PC list.

## Verification

- V-1 exercises three owners with the first HTTP List silent. Record elapsed scan time. Both healthy owners must close their missing sessions and the first keeps its own.
- V-2 tests a refresh deadline after a confirmed absence, an HTTP fault, remote recheck failure, a phone-home request timeout and recovery on the next scan. No speculative exit, no further probe for a silent owner.
- V-3 stops the caller during a runner request. Require cancellation and no later owner visit.
- V-4 defers unavailable delivery, pool and pending slot decisions and skips an unacknowledged idle retirement. Confirm a second owner is reached.
- V-5 keeps remote prompt and stranded queue watchdog work moving during a local outage. Destructive live-list queries must still propagate uncertainty.
- R-1 retains owner, lock, generation, re-adoption, cancellation and seat evidence behavior. Audit loop callers and record the decisions in the report.
- R-2 runs the requested guard batch, matched impact rows, analyzer builds, evidence diff and merge tree. No OS branch change.

One red group and one green group, sharing each project's native output. Use the existing in-process fixtures, isolated database schemas and a scripted WebSocket. Only the HTTP list measurement needs the default three-second deadline. Estimates include builds and are provisional on the shared host.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | before | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(AgentSessionRuntimeBoundedReadTests*)\|(AgentTaskDeliveryWatchdogTests*)\|(PoolDelegateReleaseUnitTests*)\|(RunnerRetireServiceUnitTests*)/C2883_*` | V-2, V-4, V-5 | before fix | 7 | 10 |
| CP-2 | red | tests/Antiphon.Server.PhoneHome.Tests | before-owners | `/*/*/(PhoneHomeReconciliationTests*)\|(PhoneHomeStrandedQueueTests*)/C2883_*` | V-1, V-2, V-3, V-5 | before fix | 5 | 4 |
| CP-3 | red | tests/Antiphon.Server.RunnerCapacity.Tests | before-slots | `/*/*/RunnerSlotServiceUnitTests/C2883_*` | V-4 | before fix | 2 | 3 |
| CP-4 | green | tests/Antiphon.Tests | sessions | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(SessionReconciliationServiceTests*)\|(AgentSessionRuntimeBoundedReadTests*)\|(WatchdogServiceTests*)\|(PoolDelegateReleaseUnitTests*)\|(RunnerRetireServiceUnitTests*)/*` | V-2, V-3, V-4, V-5, R-1 | pass | 6 | 12 |
| CP-5 | green | CP-4 | delivery | `/*/*/AgentTaskDeliveryWatchdogTests/*` | V-4 | pass | 1 | 5 |
| CP-6 | green | tests/Antiphon.Server.PhoneHome.Tests | owners | `/*/*/(PhoneHomeReconciliationTests*)\|(PhoneHomeStrandedQueueTests*)/*` | V-1, V-2, V-3, V-5 | pass | 5 | 5 |
| CP-7 | green | tests/Antiphon.Server.RunnerCapacity.Tests | slots | `/*/*/(RunnerSlotServiceUnitTests*)\|(SeatOccupancySamplerTests*)/*` | V-4, R-1 | pass | 3 | 3 |
| CP-8 | green | CP-4 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | pass | 9 | 4 |
| CP-9 | green | CP-4 | dispatch | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-2 | pass | 5 | 7 |
| CP-10 | green | CP-4 | statements | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | pass | 14 | 3 |
| CP-11 | green | tests/Antiphon.Tests.Invariants | fixtures | `/*/*/(TestFixtureCleanupGuardTests*)\|(DelegationHarnessCensusTests*)/*` | R-2 | pass | 2 | 3 |
| CP-12 | green | tests/Antiphon.Server.LandDelivery.Tests | notice | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | pass | 4 | 4 |
| CP-13 | green | CP-12 | receipts | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)/*` | R-2 | pass | 4 | 4 |
| CP-14 | green | CP-12 | watermark | `/*/*/AgentTaskLandReceiptWatermarkTests/*` | R-2 | pass | 1 | 2 |
| CP-15 | green | tests/Antiphon.Server.Expectations.Tests | debt | `/*/*/ExpectationDebtTests/*` | R-2 | pass | 1 | 3 |
| CP-16 | green | tests/Antiphon.Server.ReceiptScan.Tests | receipt-cache | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 3 |
| CP-17 | green | CP-4 | pointer | `/*/*/CodexBootPointerCanaryTests/*` | R-2 | pass | 1 | 3 |
| CP-18 | probes | tests/Antiphon.Tests | before-probes | `/*/*/(SessionReconciliationExitEvidenceTests*)\|(PoolDelegateReleaseUnitTests*)/C2883_Secondary_*` | V-2, V-4 | before fix | 2 | 5 |
