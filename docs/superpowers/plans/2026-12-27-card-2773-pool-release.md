# CARD-2773 — Preserve terminal drafts and require a current transcript

Code task `44c57db5` starts at `8b30e71d5a7dbf615c1d37a16e4278f2f922af09`. The brief and card supply the design.

- V-1 keeps a used Failed seat with unsent input. Clearing it allows the established clean-mirror release.
- V-2 holds a Failed seat on a failed read or a reader still behind. Keep one Attention item. A successful next sweep can release with no new transcript entries. Cover fresh dispatches where CARD-2767 could otherwise attempt a second read.
- V-3 protects drafts at the ordinary Succeeded and Canceled idle limit, then allows retirement when clear.
- R-1 covers the existing pool, ghost and dispatch recovery boundaries. R-2 covers policy, mechanical contracts, platform guidance, layering and the derived index through the main project's parallel invariant row and additional policy cases. R-3 covers the remaining portable impacted classes after index generation. No assigned mutation controls.

Use the existing isolated PostgreSQL fixture, a two-entry completed turn, in-process runner and fake time. No per-case child starts or sleeps. Expect seconds per case on a busy host. Keep one build per green project. Keep the full Antiphon.Tests invariant namespace for guards over all tracked files and discovery, including partial classes. Its provisional estimate is eight minutes.

Reopened selection (CP-17 through CP-20). V-4 checks Codex and Grok Failed seats, fresh and reused. A successful pull with no reader progress permits CARD-1719 release after the draft clears. V-2 also covers an explicit runner refusal. R-4 covers the changed ghost class, AgentTaskPoolTests and the parallel invariant row. The caller assigned the three CP-6 failures to a separate master check and requested no repeat of the full batch.

CP-21 checks the overlap where a fresh Codex seat has an idle turn boundary and no stored prompt. V-4 also requires CARD-1719 release there. CP-22 through CP-24 apply the same focused selection to that repair.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Server.RunnerCapacity.Tests | pool-red | `/*/*/GhostSeatReleaseTests/C2773_*` | V-1, V-2, V-3 | unexpected release or kill | 6 | 3 |
| CP-2 | green | tests/Antiphon.Server.RunnerCapacity.Tests | pool | `/*/*/GhostSeatReleaseTests/*` | V-1, V-2, V-3, R-1 | pass | 30 | 3 |
| CP-3 | green | tests/Antiphon.Tests | recovery | `/*/*/(AgentTaskPoolTests*)\|(DelegationDispatchRecoveryBoundaryTests*)/*` | R-1, R-3 | pass | 100 | 8 |
| CP-4 | green | CP-3 | parallel-invariants | `/*/*.Invariants/*/*` | R-2, R-3 | pass | 50 | 8 |
| CP-5 | green | CP-3 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 15 | 3 |
| CP-6 | green | CP-3 | dispatch | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(AgentTaskDispatchBaseGuardTests*)\|(AgentTaskSettlementRaceTests*)\|(BootStallDetectionTests*)\|(CapacityAdmissionLifecycleTests*)\|(CapacityLockOrderTests*)\|(ClaudeEffortByRoleDispatchTests*)\|(CodexDelegateDispatchTests*)\|(DelegateBundleLaunchTests*)\|(DelegationDenyHookPolicyTests*)\|(DelegationScopeLeaseTests*)\|(DelegationTestServicesTests*)\|(DispatchBaseNotificationTests*)\|(DispatcherSiblingInspectionSchedulingTests*)\|(DispatcherSweepLifetimeTests*)\|(EfProductionClockQueryTests*)\|(GrokDelegateDispatchTests*)\|(PhoneHomeRollingRunnerTests*)\|(PoolClaudeEffortTests*)\|(PreDispatchFailureDeliveryTests*)\|(PtyDeliveryCeilingsTests*)\|(RefOnlyProductionCompositionTests*)\|(SiblingToolReportBoundaryTests*)/*` | R-3 | pass | 100 | 10 |
| CP-7 | green | CP-3 | settlement | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandPublicationTests*)\|(AgentTaskReplyIntegrationTests*)\|(ChannelOutboundRecoveryTests*)\|(ChannelOutboundUnifiedPathTests*)\|(ChannelOutboundUnifiedTransportTests*)\|(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)\|(ReceiptFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-3 | pass | 100 | 10 |
| CP-8 | green | CP-3 | selection | `/*/*/(C2607ImpactReleaseTests*)\|(ImpactedClassesCensusTests*)\|(IncrementalSelectionSoundnessTests*)\|(RcImpactSelectionTests*)\|(RcInputOwnersMapTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleasePublishTests*)/*` | R-3 | pass | 100 | 5 |
| CP-9 | green | tests/Antiphon.Server.ApiKeys.Tests | apikeys | `/*/*/(AgentLaunchEnvTests*)\|(LaunchEnvLayersIntegrationTests*)/*` | R-3 | pass | 2 | 3 |
| CP-10 | green | tests/Antiphon.Server.DispatchConcurrency.Tests | dispatchconcurrency | `/*/*/(DispatchConcurrencyDispatchTests*)/*` | R-3 | pass | 1 | 3 |
| CP-11 | green | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/(ExpectationDebtTests*)/*` | R-3 | pass | 1 | 3 |
| CP-12 | green | tests/Antiphon.Server.LandDelivery.Tests | landdelivery | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-3 | pass | 8 | 6 |
| CP-13 | green | tests/Antiphon.Server.PhoneHome.Tests | phonehome | `/*/*/(PhoneHomeTaskDispatchProjectionTests*)/*` | R-3 | pass | 1 | 3 |
| CP-14 | green | tests/Antiphon.Server.ReceiptScan.Tests | receiptscan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | R-3 | pass | 2 | 3 |
| CP-15 | green | tests/Antiphon.Tests.Invariants | invariants | `/*/*/(DelegationHarnessCensusTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-3 | pass | 2 | 3 |
| CP-16 | green | tests/Antiphon.Tests.Scripts | scripts | `/*/*/(QualificationRestartTests*)\|(RcInputManifestTests*)\|(RcProjectSelectionTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-3 | pass | 5 | 6 |
| CP-17 | provider-red | tests/Antiphon.Server.RunnerCapacity.Tests | provider-red | `/*/*/GhostSeatReleaseTests/C2773_Provider*` | V-4 | missing release after draft clears | 4 | 3 |
| CP-18 | provider-green | tests/Antiphon.Server.RunnerCapacity.Tests | provider-pool | `/*/*/GhostSeatReleaseTests/*` | V-1, V-2, V-3, V-4, R-4 | pass | 40 | 3 |
| CP-19 | provider-green | tests/Antiphon.Tests | agent-pool | `/*/*/AgentTaskPoolTests/*` | R-4 | pass | 76 | 8 |
| CP-20 | provider-green | CP-19 | parallel-invariants | `/*/*.Invariants/*/*` | R-4 | pass | 50 | 8 |
| CP-21 | boundary-red | tests/Antiphon.Server.RunnerCapacity.Tests | boundary-red | `/*/*/GhostSeatReleaseTests/C2773_Codex_completed_turn_without_stored_prompt_still_qualifies_for_ghost_release` | V-4 | missing release after completed turn | 1 | 3 |
| CP-22 | boundary-green | tests/Antiphon.Server.RunnerCapacity.Tests | boundary-pool | `/*/*/GhostSeatReleaseTests/*` | V-1, V-2, V-3, V-4, R-4 | pass | 41 | 3 |
| CP-23 | boundary-green | tests/Antiphon.Tests | agent-pool | `/*/*/AgentTaskPoolTests/*` | R-4 | pass | 76 | 8 |
| CP-24 | boundary-green | CP-23 | parallel-invariants | `/*/*.Invariants/*/*` | R-4 | pass | 50 | 8 |
