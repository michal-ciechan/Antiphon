# CARD-2852 Preserve checkout warnings until launch

Code 0864def4 starts at 78ca7df7480d3145e3e4b24ed235975f3f93b704. Keep the checkout's warning drafts private on its existing event. The winning claim consumes them when it captures the existing dispatch warning intents. Keep the final dispatch event and caller route authoritative. Change the queued revision on a drain redirect. Warm the locked queue dispatch path once before its existing watchdog.

## Verification

- V-1 pauses baseline Git with a missing default. Refine and competing launch must preserve one warning. Cancel, settlement and card closure must leave none. V-2 starts from a missing default with an omitted sibling, completes remote preparation and replaces the dispatcher. Verify the two original warnings reach the caller's queue exactly once.
- V-3 holds the redirect target at capacity so the new token can only come from rebind. V-4 runs the locked queue and remote preparation selection from CARD-2848 in five fresh processes (three ordinary and two under load, Review a1f4b409 saw two failures in five).
- R-1 covers the changed classes and V-4 selection. R-2 covers the matched composition, delivery, persistence, receipt, expectation and statement-budget globs. R-3 covers policy, mechanical, platform, cleanup and layering guards. Check the diff, merge tree and an analyzer-enabled build of the changed projects. No migration, OS branch or positive controls.

## Performance budget

Use the seeded Git template, one isolated schema per case, signal the baseline pause and await mirror completion. Reuse the fake runner and clock fixtures. The remote case needs one omitted commit and one real checkout. Estimate tens of Git calls for these paths, at up to 1.8 seconds per call on Windows including launcher children. Keep the Git limiter. The rebind and queue fixtures use in-process peers. Keep the 12-second watchdog. Use TRX, test phase records and checkpoint timing, sharing each green build across rows. Minutes below are provisional for this run under CARD-1404, including cold startup. The checkpoint runner bounds slot and execution separately.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | red | tests/Antiphon.Tests | warning-red | `/*/*/DispatchPreparationTests/(C2848_*)\|(C2852_*)` | V-1, V-2 | missing warnings | 6 | 6 | false |
| CP-2 | red | CP-1 | redirect-red | `/*/*/PhoneHomeRollingRunnerTests/A_rebound_task_waits_for_capacity_on_the_redirect_target` | V-3 | stale token | 1 | 2 | false |
| CP-3 | green | tests/Antiphon.Tests | checkout | `/*/*/DispatchPreparationTests/*` | V-1, V-2, R-1 | pass | 6 | 6 | false |
| CP-4 | green | CP-3 | callers | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | V-3, R-1, R-2 | pass | 6 | 5 | false |
| CP-5 | green | CP-3 | statements | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | R-2 | pass | 1 | 2 | false |
| CP-6 | green | CP-3 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | pass | 9 | 4 | false |
| CP-7 | green | tests/Antiphon.Tests.Invariants | harness | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2, R-3 | pass | 2 | 2 | false |
| CP-8 | green | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | R-2 | pass | 1 | 2 | false |
| CP-9 | green | tests/Antiphon.Server.LandDelivery.Tests | notifications | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | pass | 4 | 3 | false |
| CP-10 | green | CP-9 | delivery-receipts | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | pass | 4 | 2 | false |
| CP-11 | green | tests/Antiphon.Server.ReceiptScan.Tests | scan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 2 | false |
| CP-12 | green | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2 | pass | 2 | 2 | false |
| CP-13 | green | CP-3 | admission-13 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-14 | green | CP-3 | admission-14 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-15 | green | CP-3 | admission-15 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | true |
| CP-16 | green | CP-3 | admission-16 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | false |
| CP-17 | green | CP-3 | admission-17 | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | V-4, R-1 | pass | 35 | 5 | false |
