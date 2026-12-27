# CARD-2808 — Retire idle finished delegates

Code task 57f4ffa4, base 160a45d9226b964b2b7647fb83164fd5296963db. The card and brief supply the design.

The dispatcher hands Failed Worktree delegates to the janitor without a reservation. The Failed owner vetoes TTL and capacity retirement. A desktop checkout has no remote mirror verdict for the ten-minute path. A used generation also fails unused-brief recovery. Retry ends a live process before starting a new attempt.

Keep the existing retirement sweep. Use the task's completion and latest session activity for the strict 24-hour floor. Keep the process on unknown ownership, transcript or publication. Use the runner's conditional terminal release under the session queue gate. Retry and delivery are supported concurrent writers. External edits to an owned checkout during release are unsupported.

- V-1 covers the desktop ceiling, no-progress and missing-brief cases, a fresh server, and all three finished outcomes. Verify SystemRequest and unchanged task outcome.
- V-2 isolates ownership, reservations, an open question, pending human input, activity and missing evidence. Verify the runner's refusal if work starts before the signal.
- V-3 covers changed files, local commits, a missing or empty checkout, origin reachability and one Attention item across repeated passes.
- R-1 covers the existing pool, release, supervision and dispatcher classes. R-2 covers the parallel invariant namespace (all tracked files, policies, mechanical contracts, guidance and layering), index, graph and final analyzer build. R-3 covers portable impacted classes, finalized from the committed diff after index generation. No assigned mutation controls.

Cost estimate for V-1 through V-3 is seconds per isolated schema on the shared PostgreSQL fixture. Use two transcript entries, a fake clock, a scripted conditional runner and the in-process Git graph. Zero CLI starts per case on either host. Reuse each project's green build. The invariant namespace needs repository-wide discovery, estimated eight minutes. Run only the listed classes outside it.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Server.RunnerCapacity.Tests | idle-red | `/*/*/GhostSeatReleaseTests/C2808_*` | V-1, V-2, V-3 | missing conditional stop and publication warning | 20 | 4 |
| CP-2 | green | tests/Antiphon.Server.RunnerCapacity.Tests | idle | `/*/*/GhostSeatReleaseTests/*` | V-1, V-2, V-3, R-1 | pass | 60 | 4 |
| CP-3 | ownership-red | tests/Antiphon.Server.RunnerCapacity.Tests | detached | `/*/*/GhostSeatReleaseTests/C2808_ambiguous_owner_cannot_fall_back_to_a_ttl_stop` | V-2 | unexpected stop after detachment or contradictory runner facts | 3 | 3 |
| CP-4 | ownership-green | tests/Antiphon.Server.RunnerCapacity.Tests | retirement | `/*/*/(GhostSeatReleaseTests*)\|(TerminalRunnerSeatReleaseTests*)/*` | V-1, V-2, V-3, R-1 | pass | 102 | 6 |
| CP-5 | final | tests/Antiphon.Tests | pool | `/*/*/(AgentTaskPoolTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(PoolDelegateReleaseUnitTests*)\|(FailedTaskSessionOwnershipUnitTests*)\|(BlockedTaskParkReleaseTests*)/*` | R-1, R-3 | pass | 100 | 9 |
| CP-6 | final | CP-5 | parallel-invariants | `/*/*.Invariants/*/*` | R-2, R-3 | pass | 50 | 8 |
| CP-7 | final | CP-5 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 15 | 3 |
| CP-8 | final | CP-5 | dispatch | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(AgentTaskDispatcherPredicateTests*)\|(AgentTaskDispatcherWiringTests*)\|(AgentTaskOverdueDeadlineTests*)\|(AgentTaskSettlementRaceTests*)\|(DispatcherSweepLifetimeRegistrationTests*)\|(DispatcherSweepLifetimeTests*)\|(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(AgentTaskCheckScheduleTests*)\|(GrokDelegateDispatchTests*)/*` | R-1, R-3 | pass | 30 | 10 |
| CP-9 | final | tests/Antiphon.Server.Supervision.Tests | supervision | `/*/*/(TaskSupervisionVisibilityTests*)/*` | R-1 | pass | 1 | 3 |
| CP-10 | final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/(AttentionServiceTests*)\|(AttentionServiceStoreUnitTests*)/*` | R-1 | pass | 2 | 4 |
| CP-11 | final | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-3 | pass | 2 | 3 |
| CP-12 | final | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/(ExpectationDebtTests*)/*` | R-3 | pass | 1 | 3 |
| CP-13 | final | tests/Antiphon.Server.LandDelivery.Tests | landdelivery | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-3 | pass | 8 | 5 |
| CP-14 | final | tests/Antiphon.Server.ReceiptScan.Tests | receiptscan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-3 | pass | 2 | 3 |
| CP-15 | final | tests/Antiphon.Tests.Invariants | invariants | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-3 | pass | 2 | 3 |
| CP-16 | final | tests/Antiphon.Server.PhoneHome.Tests | phonehome | `/*/*/(PhoneHomeTaskDispatchProjectionTests*)/*` | R-1 | pass | 1 | 3 |
| CP-17 | final | tests/Antiphon.SessionRunner.Tests | terminal | `/*/*/(TerminalSeatReleaseTests*)/*` | R-1 | pass | 1 | 3 |
