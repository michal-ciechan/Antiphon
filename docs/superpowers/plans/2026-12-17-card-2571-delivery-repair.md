# CARD-2571 delivery repair after Review cad67861

Repair base `d5d62445a58d8ccbb1a69abc01f3cc5a9f1a0096`. Run
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-delivery-repair.md --after red --expected-source-sha "$(git rev-parse HEAD)"`
after the four test commits. The red selection exercises the unchanged production code.
Run the repaired tip with `--after repair`, `--after impact` and `--after stores` in separate invocations.
On Linux supply separate writable directories outside build outputs in `DataProtection__KeyRingPath`
and `Review__Auth__KeyRingPath` for the sign-in tests. Use scheduled plan outputs for CP-26.

## Verification design

CP-9 includes all seven CP-36 cases, the earlier [polling regressions](2026-12-17-card-2571-fair-summary-delivery.md)
and C282. CP-26 retains the exact five-class reader filter. CP-2, CP-3, CP-4 and CP-14 retain the Final
guards, cleanup, API and host contracts. Other rows cover the repair range's ordinary impact classes.
The two opt-in ReviewLiveGitHubTests write to real PRs and remain excluded under CARD-0599.
No migration, OS branch or separate manual acceptance. All positive controls and discovery remain
pending for SourceLanding Mutation.

- R-18 interrupts a trusted webhook before posting and after acceptance. Restart with no polling enrollment
  and a changed head. Replaying the event must deliver the complete original reply once without rechecking.
- R-19 interrupts the oldest post on every pass through the command and global queues. The other summary,
  ordinary reply and finding sync must progress immediately. Automatic sends stop at five.
- R-20 starts at five identity failures. Observe the second PostgreSQL worker blocked on the first worker's
  claim before releasing the sixth read. Only an authorized request may reconcile after suspension.
- R-21 uses the GitHub adapter for a settled finding whose author claim falls on repository page eleven.
  Expect the verdict and publication, or an explicit failure if the PR itself exhausts the incremental listing.

## Performance budget

Use the shared polling host, isolated PRs, existing PostgreSQL fixture and in-process HTTP. No new CLI
launches per test. Retain existing deadlines. Review cad67861 measured 47m16s for the full earlier range,
including 410s on CP-26. Split the repair verification by group and keep the earlier performance Debug
obligation. Estimates are provisional for CARD-2571 using the prior 744s cold build and one minute for the
focused selection. Keep the checkpoint report, admission and execution times and TRX. Unknown phases remain
unmeasured.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-36 | red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-ff12-red/` | blockers | `/*/*/ReviewPollingApiTests/(C2571_redelivered_webhook*)\|(C2571_interrupted_posts*)\|(C2571_waiting_worker*)\|(C2571_on_demand_claims*)` | R-18 to R-21 | four blockers before repair | 7 | 14 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-ff12-polling-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1 to V-3, R-1 to R-3, R-6 to R-21, C282 | 0 failed/skipped | 138 | 3 |
| CP-26 | repair | tests/Antiphon.Tests -> bin-c2571-ff12-polling/ | readers | `/*/*/(ChangeUnitTests*)\|(ReviewBotRoundLimitGateHoldTests*)\|(ReviewCodeHostAuditTests*)\|(ReviewConversationReplySyncTests*)\|(ReviewTriggerPolicyApiTests*)/*` | CP-26 sign-in and host readers | 0 failed/skipped | 33 | 4 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-ff12-polling-rw-cp-14/` | github | `/*/*/(GitHubCodeHostTests*)\|(ReviewReplyIntentsTests*)/*` | R-1, R-9, R-12, R-21 | 0 failed/skipped | 85 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-ff12-polling/ | guards | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | Final guards | 0 failed/skipped | 86 | 2 |
| CP-30 | impact | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-ff12-publish-rw-cp-30/` | publish | `/*/*/ReviewEndToEndApiTests/*` | publication | 0 failed/skipped | 246 | 10 |
| CP-32 | impact | tests/Antiphon.Tests -> bin-c2571-ff12-publish/ | impact-32 | `/*/*/(AgentServiceIntegrationTests*)\|(ByoaBearerAndHistoryTests*)\|(FlowApiTests*)\|(GuidesApiTests*)\|(LandRecoveryWitnessUnitTests*)\|(PublishedBranchDeletionDependentsUnitTests*)\|(RemoteControlModalWatchServiceUnitTests*)\|(RemoteWorkspaceServiceUnitTests*)\|(RetrySchedulerUnitTests*)\|(ReviewCallCapWorkflowTests*)/*` | impact | Combined with CP-32-notifications, 0 failed/skipped | 86 | 5 |
| CP-32-notifications | impact | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | impact-32-notifications | `/*/*/AwayDigestNotifierUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-32. | 2 | 5 |
| CP-33 | impact | tests/Antiphon.Tests -> bin-c2571-ff12-publish/ | impact-33 | `/*/*/(ReviewCliFailureWorkflowTests*)\|(ReviewCompactSummaryWiringTests*)\|(ReviewDeckSlideTests*)\|(ReviewDelegationRunnerApiTests*)\|(ReviewEvalBudgetTests*)\|(ReviewEvalsTests*)\|(ReviewLayerReviewerCountTests*)\|(ReviewPollingPathMatchTests*)/*` | impact | 0 failed/skipped | 8 | 5 |
| CP-34 | impact | tests/Antiphon.Tests -> bin-c2571-ff12-publish/ | impact-34 | `/*/*/(ReviewRunCloseApiTests*)\|(ReviewSignInApiTests*)\|(SessionRunnerCatalogueUnitTests*)\|(SourceLandingAdmissionTests*)/*` | impact | Combined with CP-34-notifications, Combined with CP-34-contextcompaction, 0 failed/skipped | 7 | 5 |
| CP-34-notifications | impact | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | impact-34-notifications | `/*/*/ScheduledDelegatesUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-34. | 2 | 5 |
| CP-34-contextcompaction | impact | `tests/Antiphon.Server.ContextCompaction.Tests -> bin-contextcompaction-cp-34/` | impact-34-contextcompaction | `/*/*/SessionContextUsageUnitTests*/*` | impact | Run the selected context and compaction cases. Apply the combined expectation in CP-34. | 1 | 5 |
| CP-3 | stores | `tests/Antiphon.Tests.Invariants -> bin-c2571-ff12-fixtures/` | fixtures | `/*/*/(TestFixtureCleanupGuardTests*)/*` | R-4 | 0 failed/skipped | 1 | 1 |
| CP-4 | stores | `tests/Antiphon.E2E -> bin-c2571-ff12-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | 0 failed/skipped | 8 | 4 |
| CP-13 | stores | `tests/Antiphon.Server.Persistence.Tests -> bin-c2571-ff12-stores/` | stores | `/*/*/(AppDbContextModelTests*)\|(Phase9ReviewPollingStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-20, persistence | 0 failed/skipped | 14 | 4 |
| CP-8 | stores | `tests/Antiphon.Server.Review.Tests -> bin-c2571-ff12-review/` | review | `/*/*/(CardGrillUpstreamWatchTests*)\|(GitHubThreadResolutionTests*)\|(ReviewBackgroundLiveSettingsTests*)\|(ReviewCarryForwardTests*)\|(ReviewChecksWaitTests*)\|(ReviewCodeOwnersTests*)\|(ReviewConversationRepliesTests*)\|(ReviewCostFooterTests*)\|(ReviewDependencyGraphTests*)\|(ReviewDisputesTests*)\|(ReviewFindingSyncUnitTests*)\|(ReviewFixEvidenceTests*)\|(ReviewFixVerifierTests*)\|(ReviewGuardTests*)\|(ReviewKafkaTriggerTests*)\|(ReviewLayerBundleTests*)\|(ReviewLayerDriftTests*)\|(ReviewLayerReMergeTests*)\|(ReviewLayerSelectionTests*)\|(ReviewPackageSourcesTests*)\|(ReviewPauseWordingTests*)\|(ReviewRefreshWorkersTests*)\|(ReviewReviewerRowsTests*)\|(ReviewShippedChangesTests*)\|(ReviewSourceConversionTests*)\|(ReviewThreadRulesTests*)\|(ReviewThreadVerdictTests*)\|(ReviewVerifyUnitsTests*)/*` | sync, verifier, impact | 0 failed/skipped | 28 | 4 |
