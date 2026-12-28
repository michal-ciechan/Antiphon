# CARD-2848 Keep queued corrections available during launch preparation

Code f5541d03 starts at 9abf7d191470a27ace3317a512bea7b605482baf. The incident build 746d22b4e9 held the queued row across checkout and baseline Git. CARD-2817 has already split ordinary checkout and made queued refine use SKIP LOCKED. Keep that short conflict response and CARD-2828 cancellation during the final claim. Release the ordinary worktree claim for baseline capture and admit only the same queued revision after it. A competing dispatcher must be able to use the recorded checkout safely. Preserve the repository lease boundary and special claims with additional ownership requirements.

## Verification

- V-1 pauses baseline remote observation in a real Code dispatch. Probe the row from another connection. A queued reply refuses, refinement commits once, and only a fresh claim sends the corrected brief.
- V-2 pauses remote observation for cancel, closed-card settlement and competing dispatch. A cancel or settlement wins with no session. Exactly one competing claim launches. Close the card during the Git pin without settlement and require the final claim to honor it.
- R-1 covers checkout rollback, short locked refinement refusal with no edit, cancellation through launch, baseline failure and pin warnings, repository lease lifetime, admission fault handling and the remote preparer handoff.
- R-2 covers the matched dispatcher composition, delivery, receipt, expectation and statement-budget globs. R-3 covers the batched policy, mechanical, platform, cleanup and layering guards. Check evidence, merge tree and finish with one analyzer-enabled build of the changed projects. No schema or OS behavior change. Zero PCs assigned.

## Cost

Use the shared seeded Git template and a separate database schema per case. One checkout, a local bare origin, one task and at most one card. Pause a Git operation by signal, with no sleeps. Use the existing Git process limiter. Allow tens of Git starts per case, including helpers, with a provisional Windows estimate of 1.8 seconds per Git call. Share each green project build across its rows. Use the checkpoint runner's slot and 3600s row deadline with the committed SHA for each group.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | baseline-red | `/*/*/DispatchPreparationTests/C2848_*` | V-1, V-2 | queued claim blocks actions | 5 | 6 |
| CP-2 | green | tests/Antiphon.Tests | baseline | `/*/*/(DispatchPreparationTests*)\|(DispatchCancellationTests*)\|(DispatcherLeaseSpanTests*)/*` | V-1, V-2, R-1 | pass | 37 | 7 |
| CP-3 | green | CP-2 | callers | `/*/*/(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-2 | pass | 6 | 5 |
| CP-4 | green | CP-2 | statements | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | R-2 | pass | 1 | 2 |
| CP-5 | green | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | pass | 9 | 4 |
| CP-6 | green | tests/Antiphon.Tests.Invariants | harness | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2, R-3 | pass | 2 | 2 |
| CP-7 | green | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | R-2 | pass | 1 | 2 |
| CP-8 | green | tests/Antiphon.Server.LandDelivery.Tests | notifications | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | pass | 4 | 3 |
| CP-9 | green | CP-8 | delivery-receipts | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | pass | 4 | 2 |
| CP-10 | green | tests/Antiphon.Server.ReceiptScan.Tests | scan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-2 | pass | 2 | 2 |
| CP-11 | green | CP-2 | admission | `/*/*/(DispatcherLockedQueueTests*)\|(RemoteWorkspacePreparerTests*)/*` | R-1 | pass | 35 | 5 |
