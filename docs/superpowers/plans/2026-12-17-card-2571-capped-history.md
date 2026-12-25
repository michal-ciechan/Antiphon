# CARD-2571 capped conversation history after Review 0e9cc653

Repair base `46dc24d57eae700d2a2c267b5b2795b8ef69ae18`. Run
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-capped-history.md --after red --expected-source-sha "$(git rev-parse HEAD)"`
on the unchanged production tree. CP-37 reproduced both command failures. Its sync case
queried the unmapped ImportedCommentId. Use `--after sync` for the corrected red witness
against persistent markers, then `--after repair` for the repaired commit.
Set writable isolated DataProtection__KeyRingPath and Review__Auth__KeyRingPath outside build outputs.

## Verification design

- R-22 exercises a trusted check on ten full pages of PR history, with a claim on page one.
  A host 406 must leave the polling claim retryable. The page limit must commit one refusal
  without a decision, node, verdict or summary. Prove progress through the cursor to comment
  1001 and separately through the webhook receipt and refresh queue, including redelivery.
- R-23 syncs the same crowded PR. A fresh database scope must see both the qualifying
  first-page comment and the submitted review. R-21 retains the on-demand HTTP 503.
- CP-9 includes CP-37 and the [prior delivery cases](2026-12-17-card-2571-delivery-repair.md)
  for V-1 to V-3, R-1 to R-3, R-6 to R-21 and C282. CP-3 and CP-4 cover R-4 and R-5.
  The remaining selections are the Final profile guards and repair-range impact readers.
  CARD-0599 excludes the opt-in ReviewLiveGitHubTests that write real PRs. Capped readers
  remain with rc. No migration, OS branch or manual environment. SourceLanding Mutation owns
  discovery and all controls.

## Integration with GitHub #335

The reaction reader on master added a method next to the delivery read and a field next to
the comment count. Group the two conversation reads together and keep the count on the same
GraphQL connection as the nodes. Name its local variable commentTotal to distinguish it from
the reaction count. The original repair passed all 1,274 cases at 64dd78c404. Use fresh outputs
for the shared interface and adapter at the new tip.

## Performance budget

Share the existing host and PostgreSQL setup across isolated PRs with scripted HTTP and no new
CLI launches. Retain the existing deadlines. Use one isolated build per project and group,
reusing the sealed application output. The provisional CARD-2571 estimates reflect the prior
Review's 822s and 853s builds. Retain admission, execution, TRX and available phase records
with the run. Unavailable phases are unknown. The earlier 60m27s Review needs performance Debug.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-37 | red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-3366-red/` | capped | `/*/*/ReviewPollingApiTests/C2571_capped_history_*` | R-22, R-23 | three failures before repair | 3 | 15 |
| CP-38 | sync | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-3366-sync/` | sync | `/*/*/ReviewPollingApiTests/C2571_capped_history_sync_imports_the_early_comment_and_submitted_review` | R-23 | missing durable imports before repair | 1 | 11 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-3366-tip-main-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1 to V-3, R-1 to R-3, R-6 to R-23, C282 | 0 failed/skipped | 141 | 14 |
| CP-26 | repair | tests/Antiphon.Tests -> bin-c2571-3366-tip-main/ | readers | `/*/*/(ChangeUnitTests*)\|(ReviewBotRoundLimitGateHoldTests*)\|(ReviewCodeHostAuditTests*)\|(ReviewConversationReplySyncTests*)\|(ReviewTriggerPolicyApiTests*)/*` | CP-26 sign-in and host readers | 0 failed/skipped | 33 | 4 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-3366-tip-main-rw-cp-14/` | github | `/*/*/(GitHubCodeHostTests*)\|(ReviewReplyIntentsTests*)/*` | R-1, R-9, R-12, R-21 | 0 failed/skipped | 85 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-3366-tip-main/ | guards | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | Final guards | 0 failed/skipped | 86 | 2 |
| CP-30 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-3366-tip-main-rw-cp-30/` | publish | `/*/*/ReviewEndToEndApiTests/*` | publication | 0 failed/skipped | 246 | 10 |
| CP-32 | repair | tests/Antiphon.Tests -> bin-c2571-3366-tip-main/ | impact-32 | `/*/*/(AgentServiceIntegrationTests*)\|(FlowApiTests*)\|(GuidesApiTests*)\|(LandRecoveryWitnessUnitTests*)\|(PublishedBranchDeletionDependentsUnitTests*)\|(RemoteControlModalWatchServiceUnitTests*)\|(RemoteWorkspaceServiceUnitTests*)\|(RetrySchedulerUnitTests*)\|(ReviewCallCapWorkflowTests*)/*` | impact | Combined with CP-32-notifications, 0 failed/skipped | 86 | 5 |
| CP-32-notifications | repair | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | impact-32-notifications | `/*/*/AwayDigestNotifierUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-32. | 2 | 5 |
| CP-33 | repair | tests/Antiphon.Tests -> bin-c2571-3366-tip-main/ | impact-33 | `/*/*/(ReviewCompactSummaryWiringTests*)\|(ReviewDeckSlideTests*)\|(ReviewDelegationRunnerApiTests*)\|(ReviewEvalBudgetTests*)\|(ReviewExecutorApiTests*)\|(ReviewEvalsTests*)\|(ReviewLayerReviewerCountTests*)\|(ReviewPollingPathMatchTests*)/*` | impact | 0 failed/skipped | 8 | 5 |
| CP-34 | repair | tests/Antiphon.Tests -> bin-c2571-3366-tip-main/ | impact-34 | `/*/*/(ReviewRunCloseApiTests*)\|(ReviewSignInApiTests*)\|(SessionRunnerCatalogueUnitTests*)\|(SourceLandingAdmissionTests*)/*` | impact | Combined with CP-34-notifications, Combined with CP-34-contextcompaction, 0 failed/skipped | 7 | 5 |
| CP-34-notifications | repair | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-32/` | impact-34-notifications | `/*/*/ScheduledDelegatesUnitTests*/*` | impact | Run the selected notification and schedule cases. Apply the combined expectation in CP-34. | 2 | 5 |
| CP-34-contextcompaction | repair | `tests/Antiphon.Server.ContextCompaction.Tests -> bin-contextcompaction-cp-34/` | impact-34-contextcompaction | `/*/*/SessionContextUsageUnitTests*/*` | impact | Run the selected context and compaction cases. Apply the combined expectation in CP-34. | 1 | 5 |
| CP-3 | repair | `tests/Antiphon.Tests.Invariants -> bin-c2571-3366-tip-fixtures/` | fixtures | `/*/*/(TestFixtureCleanupGuardTests*)/*` | R-4 | 0 failed/skipped | 1 | 1 |
| CP-4 | repair | `tests/Antiphon.E2E -> bin-c2571-3366-tip-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | 0 failed/skipped | 8 | 4 |
| CP-8 | repair | `tests/Antiphon.Server.Review.Tests -> bin-c2571-3366-tip-review/` | review | `/*/*/(CardGrillUpstreamWatchTests*)\|(GitHubThreadResolutionTests*)\|(ReviewBackgroundLiveSettingsTests*)\|(ReviewCarryForwardTests*)\|(ReviewChecksWaitTests*)\|(ReviewCodeOwnersTests*)\|(ReviewConversationRepliesTests*)\|(ReviewCostFooterTests*)\|(ReviewDeltaReviewedHeadTests*)\|(ReviewDependencyGraphTests*)\|(ReviewDiffSourceTests*)\|(ReviewDisputesTests*)\|(ReviewDryRunStatusParseTests*)\|(ReviewFileConventionsTests*)\|(ReviewFixEvidenceTests*)\|(ReviewFixVerifierTests*)\|(ReviewGuardTests*)\|(ReviewIntakeResolverTests*)\|(ReviewKafkaTriggerTests*)\|(ReviewLayerBundleTests*)\|(ReviewLayerDriftTests*)\|(ReviewLayerReMergeTests*)\|(ReviewLayerSelectionTests*)\|(ReviewPackageSourcesTests*)\|(ReviewPauseWordingTests*)\|(ReviewRefreshWorkersTests*)\|(ReviewReviewerRowsTests*)\|(ReviewShippedChangesTests*)\|(ReviewSizeTests*)\|(ReviewSourceConversionTests*)\|(ReviewThreadRulesTests*)\|(ReviewThreadVerdictTests*)\|(ReviewVerifyUnitsTests*)/*` | sync, verifier, impact | 0 failed/skipped | 33 | 4 |
