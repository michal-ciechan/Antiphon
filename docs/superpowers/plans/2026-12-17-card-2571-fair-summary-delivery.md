# CARD-2571 exact receipts and fair delivery

The new Code subject starts at `b11603ef36e2f8a8ecd9f100ed47832d3985606b`.
The 33 picks through `55db65eff19d0dac39d40c965d4fe4a8a5912ea4` reproduce the tree of that base combined
with the previous subject. This manifest consolidates the [prior selections](2026-12-17-card-2571-summary-replay.md)
for this full change. Use `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-fair-summary-delivery.md --after red --expected-source-sha "$(git rev-parse HEAD)"`
before the fixes and repeat with `--after repair`, then `--after stores` on the fixed tip. Each group uses
fresh isolated outputs and reuses its own sealed build per project.

## Verification design

- R-15 compares the full case-insensitive REST login. Exact app comments (including a valid audit suffix
  and legacy format) earn the receipt. The bare login must leave the stored receipt empty and prevent
  a resend. The thread recovery controls still exercise GraphQL bot slugs.
- R-16 leaves twenty earlier ordinary acknowledgements pending in PostgreSQL while the repository feed
  fails. Two poll passes must produce exactly one copy of the stored summary through the healthy PR endpoint.
- R-17 loses the first response, observes six failed identity reads and a warning with one send, then exhausts
  five posts of the later fixed verdict. With identity still unavailable, each authorized entry point must
  try the original once and deliver the later verdict once, without another verification decision. Automatic recovery and a new command in one poll share one attempt.
- CP-9 includes all historical polling selections (CP-1, CP-15, CP-18 through CP-25), covering V-1 same head,
  V-2 trusted commands, V-3 author claims, R-1 excluded claims, R-2 publication and resolution, R-3 closed runs,
  R-6 thread ownership, R-7 interrupted HTTP delivery, R-8 command recovery, R-9 listing caps, R-10 exhaustion,
  R-11 full content, R-12 moving pages, R-13 read rotation, R-14 legacy replay and C282. R-4 checks fixture
  cleanup and R-5 checks API contracts. CP-14 includes the reply parser. The remaining rows include the named
  stores, readers and Final guards, plus ordinary impact classes from the whole base range. CARD-0599 excludes
  both opt-in ReviewLiveGitHubTests methods that write real PRs. Capped readers stay with rc qualification.
- No separate manual environment, migration or changed OS branch. All controls and discovery remain pending
  for SourceLanding Mutation.

## Performance budget

Use the shared polling host, isolated PRs and scripted code host with zero new CLI launches per case.
Keep the existing deadlines. The previous 34m53s Review needs performance Debug, including 1065s in
the seven application readers. Split that row across the two expensive API fixtures and the remaining
classes. The focused selection should take a minute beyond the previous 744s cold main build.
Estimates for CARD-2571 are provisional pending fresh timings. Retain build and admission waits,
TRX durations and available phase records with the checkpoint run. Missing phases remain unknown.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-28 | red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-before/` | red | `/*/*/ReviewPollingApiTests/(C2571_quoted_command_tags_cannot_acknowledge_a_summary*)\|(C2571_an_accepted_summary_is_never_reposted_after_interruption*)\|(C2571_a_failed_ordinary_batch_cannot_starve_a_command_summary*)\|(C2571_a_poll_replays_each_summary_at_most_once*)\|(C2571_a_suspended_delivery_cannot_hide_an_exhausted_fixed_verdict*)` | R-15 to R-17 | false receipts and both starvation paths | 19 | 14 |
| CP-29 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-tip-rw-cp-29/` | fixed | `/*/*/ReviewPollingApiTests/(C2571_quoted_command_tags_cannot_acknowledge_a_summary*)\|(C2571_an_accepted_summary_is_never_reposted_after_interruption*)\|(C2571_a_failed_ordinary_batch_cannot_starve_a_command_summary*)\|(C2571_a_poll_replays_each_summary_at_most_once*)\|(C2571_a_suspended_delivery_cannot_hide_an_exhausted_fixed_verdict*)` | R-15 to R-17 | 0 failed/skipped | 19 | 14 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-tip-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1 to V-3, R-1 to R-3, R-6 to R-17, C282 | 0 failed/skipped | 122 | 3 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-tip-rw-cp-14/` | github | `/*/*/(GitHubCodeHostTests*)\|(ReviewReplyIntentsTests*)/*` | R-1, R-9, R-12 | 0 failed/skipped | 72 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-5a6f-tip/ | guards | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | Final guards | 0 failed/skipped | 86 | 2 |
| CP-26 | repair | tests/Antiphon.Tests -> bin-c2571-5a6f-tip/ | readers | `/*/*/(ChangeUnitTests*)\|(ReviewBotRoundLimitGateHoldTests*)\|(ReviewCodeHostAuditTests*)\|(ReviewConversationReplySyncTests*)\|(ReviewTriggerPolicyApiTests*)/*` | ICodeHost readers | 0 failed/skipped | 5 | 4 |
| CP-30 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-tip-rw-cp-30/` | publish | `/*/*/ReviewEndToEndApiTests/*` | publication | 0 failed/skipped | 1 | 10 |
| CP-31 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-5a6f-tip-rw-cp-31/` | executor | `/*/*/ReviewExecutorApiTests/*` | executor | 0 failed/skipped | 1 | 8 |
| CP-32 | repair | tests/Antiphon.Tests -> bin-c2571-5a6f-tip/ | application-0 | `/*/*/(AgentServiceIntegrationTests*)\|(ByoaBearerAndHistoryTests*)\|(FlowApiTests*)\|(GuidesApiTests*)\|(LandRecoveryWitnessUnitTests*)\|(PublishedBranchDeletionDependentsUnitTests*)\|(RemoteControlModalWatchServiceUnitTests*)\|(RemoteWorkspaceServiceUnitTests*)\|(RetrySchedulerUnitTests*)\|(ReviewActivationEvalTests*)\|(ReviewCallCapWorkflowTests*)/*` | impact | Combined with CP-32-notifications, 0 failed/skipped | 86 | 6 |
| CP-32-notifications | repair | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | application-0-notifications | `/*/*/AwayDigestNotifierUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-32. | 2 | 6 |
| CP-33 | repair | tests/Antiphon.Tests -> bin-c2571-5a6f-tip/ | application-1 | `/*/*/(ReviewCliFailureWorkflowTests*)\|(ReviewCompactSummaryWiringTests*)\|(ReviewDeckSlideTests*)\|(ReviewDelegationRunnerApiTests*)\|(ReviewEvalBudgetTests*)\|(ReviewEvalsTests*)\|(ReviewLayerReviewerCountTests*)\|(ReviewOutboxNodeEffectsTests*)\|(ReviewPackDispatchApiTests*)\|(ReviewPollingPathMatchTests*)\|(ReviewReviewerActivityTests*)\|(ReviewRoundComingBehindTests*)/*` | impact | 0 failed/skipped | 12 | 6 |
| CP-34 | repair | tests/Antiphon.Tests -> bin-c2571-5a6f-tip/ | application-2 | `/*/*/(ReviewRoundsPolicyTests*)\|(ReviewRunCloseApiTests*)\|(ReviewRunIntakeApiTests*)\|(ReviewSignInApiTests*)\|(RunnerBranchContractDocumentationTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)\|(SessionRunnerCatalogueUnitTests*)\|(SourceLandingAdmissionTests*)\|(TrustedProxyCurrentUserTests*)/*` | impact | Combined with CP-34-notifications, Combined with CP-34-contextcompaction, 0 failed/skipped | 68 | 6 |
| CP-34-notifications | repair | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | application-2-notifications | `/*/*/ScheduledDelegatesUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-34. | 2 | 6 |
| CP-34-contextcompaction | repair | `tests/Antiphon.Server.ContextCompaction.Tests -> bin-contextcompaction-cp-34/` | application-2-contextcompaction | `/*/*/SessionContextUsageUnitTests*/*` | impact | Run the selected context and compaction cases. Apply the combined expectation in CP-34. | 1 | 6 |
| CP-3 | stores | `tests/Antiphon.Tests.Invariants -> bin-c2571-5a6f-fixtures/` | fixtures | `/*/*/(BlockedTaskParkProjectionTests*)\|(CodexBoundaryGuardTests*)\|(HerdrBoundaryGuardTests*)\|(PipelineDefinitionDocumentationTests*)\|(PostgresConnectionPolicyGuardTests*)\|(StandingPipelinePolicyDocumentationTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-4 and impact | 0 failed/skipped | 7 | 1 |
| CP-4 | stores | `tests/Antiphon.E2E -> bin-c2571-5a6f-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | 0 failed/skipped | 8 | 4 |
| CP-13 | stores | `tests/Antiphon.Server.Persistence.Tests -> bin-c2571-5a6f-stores/` | stores | `/*/*/(AppDbContextModelTests*)\|(Phase9ReviewFindingSyncStoreTests*)\|(Phase9ReviewPollingStoreTests*)\|(Phase9ReviewServiceStoreTests*)\|(Phase9ReviewWalkStoreTests*)\|(ReviewContextLookupSchemaTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | stores and models | 0 failed/skipped | 30 | 4 |
| CP-8 | stores | `tests/Antiphon.Server.Review.Tests -> bin-c2571-5a6f-review/` | review | `/*/*/(GitHubThreadResolutionTests*)\|(ReviewChecksWaitTests*)\|(ReviewConversationRepliesTests*)\|(ReviewFindingSyncUnitTests*)/*` | host and sync | 0 failed/skipped | 33 | 3 |
| CP-27 | stores | CP-8 | verification | `/*/*/(ReviewDeltaReviewedHeadTests*)\|(ReviewDependencyGraphTests*)\|(ReviewDiffSourceTests*)\|(ReviewFileConventionsTests*)\|(ReviewFixVerifierTests*)\|(ReviewIntakeResolverTests*)\|(ReviewLayerBundleTests*)\|(ReviewLayerDriftTests*)\|(ReviewPackageSourcesTests*)\|(ReviewShippedChangesTests*)\|(ReviewSizeTests*)\|(ReviewThreadRulesTests*)\|(ReviewThreadVerdictTests*)/*` | ICodeHost readers | 0 failed/skipped | 13 | 2 |
| CP-35 | stores | CP-8 | related | `/*/*/(CardGrillUpstreamWatchTests*)\|(ReviewApprovalBarTests*)\|(ReviewBackgroundLiveSettingsTests*)\|(ReviewBaseMovedScopeTests*)\|(ReviewCallCapTests*)\|(ReviewCarryForwardTests*)\|(ReviewCodeOwnersTests*)\|(ReviewContextPlanTests*)\|(ReviewCostFooterTests*)\|(ReviewCostReportTests*)\|(ReviewCostSummaryTests*)\|(ReviewCredentialHotReloadTests*)\|(ReviewCredentialProfileTests*)\|(ReviewDisputesTests*)\|(ReviewEvalCaseSnapshotTests*)\|(ReviewEvalServiceUnitTests*)\|(ReviewExtensionTests*)\|(ReviewFactsBlockTests*)\|(ReviewFindingPlacementViewTests*)\|(ReviewFixEvidenceTests*)\|(ReviewGuardTests*)\|(ReviewKafkaTriggerTests*)\|(ReviewLayerReMergeTests*)\|(ReviewLayerSelectionTests*)\|(ReviewLearnBackfillServiceUnitTests*)\|(ReviewModelCacheManifestTests*)\|(ReviewPauseWordingTests*)\|(ReviewPendingRoundsTests*)\|(ReviewPublishSummaryTests*)\|(ReviewRefreshWorkersTests*)\|(ReviewReplyDeferralTests*)\|(ReviewReviewerRowsTests*)\|(ReviewRunSectionsTests*)\|(ReviewShippedRangeSelectionTests*)\|(ReviewSourceConversionTests*)\|(ReviewSummaryDetailsTests*)\|(ReviewSupersededUsageTests*)\|(ReviewTraceExportTests*)\|(ReviewUnreviewedChangeTests*)\|(ReviewVerificationTests*)\|(ReviewVerifyUnitsTests*)\|(ReviewWalkUnitTests*)\|(ReviewWorkflowOverlayReMergeTests*)/*` | impact | 0 failed/skipped | 43 | 4 |
