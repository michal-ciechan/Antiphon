# CARD-2848 Checkout and launch events

Code f71ac23d starts at 3f930235c46505a8153dd0ab9cd9f89c498aceb5. Save checkout details and private CARD-2852 warning drafts as Created. Only a committed launch records Dispatched. Use task creation and real requeue times for queue age. Inspect the event readers and the current release for older checkout records. No migration, OS branch or positive controls.

## Verification

- V-1 reproduces the six C540 rollbacks at base. Keep their assertions unchanged. Confirm that a prepared checkout, failed baseline and cancellation have no dispatch. Keep checkout ancestry and one session event on success. Include CARD-2848 V-1 and V-2 covering correction, competing dispatch, cancellation and card closure during Git.
- V-2 checks warning delivery across corrected, competing, retried and remote launches and no delivery after cancellation (CARD-2852 V-1 and V-2). Verify that a later Created row cannot move queue age.
- V-3 retains the drain redirect revision check. V-4 retains the five fresh admission processes from CARD-2852 for the flake seen by Review a1f4b409. Run three serial and two with other checkpoint work.
- R-1 covers the direct classes, holds, retry accounting, cancellation, lease lifetime, locked queue and remote preparation. R-2 covers matched composition, statement, delivery, receipt, expectation and persistence classes. R-3 covers policy, mechanical, platform, cleanup and layering guards plus evidence-diff, merge tree and one final analyzer-enabled build.

## Cost

Use the six already committed tests for the base run. Run changed methods before the repair, then the full named classes together with the union of both cards' green rows. Reuse the existing isolated schemas, seeded Git template, real checkout and signal-driven pauses. The added event checks use the same fixtures and add no child processes. The queue calculation uses fixed dates in process. Allow tens of Git calls per integration case at up to 1.8 seconds per call on Windows. Preserve existing limiters and timeouts. Share one native build per project and source. Record per-row times and counts with the checkpoint tool. Estimates include cold startup on a shared host.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | base | tests/Antiphon.Tests | rollback | `/*/*/AgentTaskDispatchBaseGuardTests/C540_ClaimRollback*` | V-1 | six phantom dispatches | 6 | 6 | false |
| CP-2 | red | tests/Antiphon.Tests | preparation-red | `/*/*/DispatchPreparationTests/(C2848_*)\|(C2852_*)` | V-1, V-2 | early dispatch | 6 | 6 | false |
| CP-3 | red | CP-2 | baseline-red | `/*/*/DispatchBaseNotificationTests/C508_RefusedClaimHasNoIntent` | V-1 | failed baseline dispatch | 6 | 3 | false |
| CP-4 | red | CP-2 | continuity-red | `/*/*/AgentTaskWorktreeContinuityTests/T0442_V01_create_dispatch_and_land_inherited_history` | V-1 | wrong checkout type | 3 | 3 | false |
| CP-5 | red | tests/Antiphon.Server.Expectations.Tests | queue-red | `/*/*/ExpectationPipelineTests/C650_Requeue_resets_age_but_Held_does_not` | V-2 | queue clock reset | 1 | 2 | false |
| CP-6 | green | tests/Antiphon.Tests | rollback | `/*/*/AgentTaskDispatchBaseGuardTests/*` | V-1, R-1 | pass | 6 | 6 | false |
| CP-7 | green | CP-6 | checkout | `/*/*/(DispatchBaseNotificationTests*)\|(AgentTaskWorktreeContinuityTests*)\|(DispatchBaseWarningIntentUnitTests*)/*` | V-1, V-2, R-1 | pass | 10 | 6 | false |
| CP-8 | green | CP-6 | baseline | `/*/*/(DispatchPreparationTests*)\|(DispatchCancellationTests*)\|(DispatcherLeaseSpanTests*)/*` | V-1, V-2, R-1 | pass | 37 | 7 | false |
| CP-9 | green | CP-6 | holds | `/*/*/(DispatchHoldVisibilityTests*)\|(AgentTaskPipelineStatusTests*)/*` | R-1 | pass | 2 | 4 | false |
| CP-10 | green | CP-6 | callers | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | V-3, R-1, R-2 | pass | 6 | 5 | false |
| CP-11 | green | CP-6 | statements | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | R-2 | pass | 1 | 2 | false |
| CP-12 | green | CP-6 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | pass | 9 | 4 | false |
| CP-13 | green | CP-6 | admission-13 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-14 | green | CP-6 | admission-14 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-15 | green | CP-6 | admission-15 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-16 | green | CP-6 | admission-16 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | false |
| CP-17 | green | CP-6 | admission-17 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | false |
| CP-18 | green | tests/Antiphon.Tests.Invariants | harness | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2, R-3 | pass | 2 | 2 | false |
| CP-19 | green | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/(ExpectationDebtTests*)\|(ExpectationPipelineTests*)\|(ExpectationSnapshotTests*)/*` | V-2, R-2 | pass | 3 | 3 | false |
| CP-20 | green | tests/Antiphon.Server.LandDelivery.Tests | notifications | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | pass | 4 | 3 | false |
| CP-21 | green | CP-20 | delivery-receipts | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | pass | 4 | 2 | false |
| CP-22 | green | tests/Antiphon.Server.ReceiptScan.Tests | scan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 2 | false |
| CP-23 | green | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9ExpectationSnapshotStoreTests*)/*` | R-2 | pass | 3 | 2 | false |
| CP-24 | green | tests/Antiphon.Server.CapacityAdmission.Tests | retry | `/*/*/CapacityAdmissionLifecycleTests/*` | R-1 | pass | 1 | 3 | false |
