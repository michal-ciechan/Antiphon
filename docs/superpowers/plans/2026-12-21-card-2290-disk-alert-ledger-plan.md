# CARD-2290 durable disk alerts, ledger only

The December 21 decision replaces the two-writer S1 design from the parked
5028c2050b36166654769e37e9f002b441d59690. Only PostgreSQL can create a durable
crossing. An observation and its pending alert commit together. Keep the first
identity and payload through low samples, retries and restart. A fresh recovery
rearms the threshold. Coalesce recrossings while an alert is pending.
Keep a bounded in-memory queue while the ledger is unavailable. An observation
lost to both a failed commit and process death cannot be replayed. Never publish
from the queue. Leave the 20 GiB hold and all admission rules alone.

## Verification design

Use the S1 I-1 through I-14 cases with the fallback scenarios replaced by
ledger outage, later-sample restart and queue overflow witnesses. The S1
receipt for an eligible sink is the existing broker routing stamp. The flusher
recovers Warning and Error from the ledger too. With no eligible sink, Warning
and Error retain their existing intake-only outcome and Critical stays pending.
Broker acceptance followed by interruption before the stamp can repeat a digest
after restart using the same alert IDs. Provider receipts and admission are
outside this change. Use the existing single active flusher
handoff during rollout. Restart the server after applying the additive schema.

- V-1. Force route intake refusal and replace the poller and cache. A later low
  sample must replay the first UUID, with one stored alert. CP-1 fails here.
- V-2. Exercise the production ledger, indexed replay, route settlement and
  alert lifetime, including the 15% Warning and 8% Critical crossings.
- R-1. Exercise capture failure, recovery, coalescing, replay races, stale
  observations, rollback and invalid rows. During ledger failure require zero
  independent inserts or sends. Preserve existing volume and escalation tests.
- R-2. Exercise fresh install, upgrade and model agreement through the migration
  selector. Inspect Down and ordering against the latest master migration.

## Performance budget

Provisional estimates from the parked S1 plan are nine minutes for each server
build and test row and seven for migrations. Use one migrated PostgreSQL template
per process, disposable clones, synthetic samples, a fake clock and in-process
routing. No real adapter, live disk changes or per-case CLI. Keep measured row,
queue and build costs in the checkpoint receipts. Run matched impact rows at the
green tip, sharing verified builds. No platform-specific production branch.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-red | tests/Antiphon.Tests -> bin-c2290-red/ | red | `/*/Antiphon.Tests.Application/WorkspaceDiskAlertIntakeTests/pending_crossing_keeps_its_id_after_restart` | V-1 | original ID assertion fails | 1 | 9 | true |
| CP-2 | S1 | tests/Antiphon.Tests -> bin-c2290-green/ | green | `/*/Antiphon.Tests.Application/(WorkspaceDiskAlertIntakeTests*)\|(HostStatsPollServiceTests*)\|(AlertRoutingTests*)/*` | V-1 V-2 R-1 | all pass | 34 | 9 | true |
| CP-3 | S1 | tests/Antiphon.Migrations.Tests -> bin-c2290-3/ | impact-3 | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationWindowGuardTests*)\|(RestrictCapabilityScopeDeleteMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | R-2 and matched guards | all pass | 6 | 7 | true |
| CP-4 | S1 | tests/Antiphon.Tests -> bin-c2290-4/ | impact-4 | `/*/*/(AgentAttachHerdrTests*)\|(AgentBundleAttachmentTests*)\|(AgentSessionCancelledTurnTests*)\|(AgentSessionRuntimeTests*)\|(AgentSupervisionTests*)\|(AgentTaskAutoTitleTests*)\|(AgentTaskCheckInterpreterTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(C1514HostLoadHistoryTests*)\|(C1677DiskAlarmTests*)\|(C1729LayeringGuardTests*)\|(C2126HostStatsSampleTests*)\|(C2126PhoneHomeHostStatsTests*)\|(CapacityAdmissionLifecycleTests*)\|(ChannelBridgeTests*)\|(ChannelOutboundDeliveryTests*)\|(ChannelOutboundRecoveryTests*)\|(DelegationCapabilityTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DesktopLaunchMemoryAdmissionTests*)\|(DispatchBaseNotificationTests*)\|(DispatcherLockedQueueTests*)\|(DurableRunnerSpillReceiptTests*)\|(ExpectationSnapshotTests*)\|(HerdrAlwaysOnChannelParityTests*)\|(HostStatsEndpointTests*)\|(HostStatsPollCancellationTests*)\|(ImpactedClassesSelectorTests*)\|(LegacyCheckNotePublicationTests*)\|(ReviewDeckSlideTests*)\|(ReviewOnlyStartupCompositionTests*)\|(ReviewSignInApiTests*)\|(RunnerDefaultMigrationTests*)\|(RunnerSlotEndpointTests*)\|(SeatOccupancySamplerPostgresTests*)\|(SessionHealthTests*)\|(SessionReconciliationServiceTests*)\|(SpecialistExecutionIdentityTests*)\|(TaskPlatformDispatchTests*)\|(TestDbFixtureLifecycleTests*)\|(TestLaneCategoryGuardTests*)\|(TrustedProxyCurrentUserTests*)\|(WorktreeDefaultCallerTests*)\|(WorktreeRetirementRaceTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | R-2 and matched guards | Combined with CP-4-notifications, Combined with CP-4-cards, Combined with CP-4-dataretention, all pass | 1493 | 12 | true |
| CP-4-notifications | S1 | `tests/Antiphon.Server.Notifications.Tests -> bin-notifications-cp-4/` | impact-4-notifications | `/*/*/(AlertPersistencePostgresTests*)\|(AlertPersistenceTests*)/*` | R-2 and matched guards | Run the selected notification and schedule cases. Apply the combined expectation in CP-4. | 5 | 12 | true |
| CP-4-cards | S1 | `tests/Antiphon.Server.Cards.Tests -> bin-cards-cp-4/` | impact-4-cards | `/*/*/CardDiagnosisApplyTests*/*` | R-2 and matched guards | Run the selected card and board cases. Apply the combined expectation in CP-4. | 1 | 12 | true |
| CP-4-dataretention | S1 | `tests/Antiphon.Server.DataRetention.Tests -> bin-dataretention-cp-4/` | impact-4-dataretention | `/*/*/(DataRetentionServiceTests*)\|(LogRetentionTests*)/*` | R-2 and matched guards | Run all selected retention cases. Apply the combined expectation in CP-4. | 2 | 12 | true |
| CP-5 | S1 | tests/Antiphon.Tests.Invariants -> bin-c2290-5/ | impact-5 | `/*/*/(AdditiveMigrationRuleWitnessTests*)\|(CodexBoundaryGuardTests*)\|(HerdrBoundaryGuardTests*)\|(HostedPumpCancellationGuardTests*)\|(PostgresConnectionPolicyGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 and matched guards | all pass | 6 | 4 | true |
| CP-6 | S1 | tests/Antiphon.Server.Persistence.Tests -> bin-c2290-6/ | impact-6 | `/*/*/(AppDbContextModelTests*)\|(Phase9AlertRoutingAndRefOnlyStoreTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2 and matched guards | all pass | 6 | 5 | true |
| CP-7 | S1 | tests/Antiphon.Messaging.Tests -> bin-c2290-7/ | impact-7 | `/*/*/(InboxConversationMigrationTests*)/*` | R-2 and matched guards | all pass | 1 | 4 | true |
| CP-8 | S1 | tests/Antiphon.Server.AgentTui.Tests -> bin-c2290-8/ | impact-8 | `/*/*/(AgentTuiSecretMigrationPolicyTests*)/*` | R-2 and matched guards | all pass | 1 | 4 | true |
| CP-9 | S1 | tests/Antiphon.Server.PhoneHome.Tests -> bin-c2290-9/ | impact-9 | `/*/*/(PhoneHomeTaskDispatchProjectionTests*)/*` | R-2 and matched guards | all pass | 1 | 4 | true |
| CP-10 | S1 | tests/Antiphon.Server.Review.Tests -> bin-c2290-10/ | impact-10 | `/*/*/(ReviewFileClassifierTests*)/*` | R-2 and matched guards | all pass | 1 | 4 | true |
| CP-11 | S1 | tests/Antiphon.SessionRunner.Tests -> bin-c2290-11/ | impact-11 | `/*/*/(HostStatsEndpointTests*)/*` | R-2 and matched guards | all pass | 1 | 4 | true |
| CP-12 | S1 | tests/Antiphon.E2E -> bin-c2290-12/ | impact-12 | `/*/*/(ContractSnapshotTests*)/*` | R-2 and matched guards | all pass | 1 | 8 | true |
