# CARD-2833 attention settlement verification

The [investigation](2026-12-28-attention-list.md#3-when-each-kind-may-end) defines the rules.
This record maps the named checkpoint receipts to the verification scope for slices 6, 5, 7, 8 and 9.
The investigation had no numbered checkpoint table. The IDs below index the original group names.

## Verification design

- Present 32 superseded late notices before a new pending one. An earlier read of
  the failure cannot confirm the late report. The notice's own Told state records that receipt.
  Check a later success against failure, an older success and unrelated cardless work.
- Pair receipt time and caller identity on both completion paths. Exercise a real
  blocked-seat sweep with a matching receipt and an unanswered question.
- Mix pending and ended requests on one task. Keep a refusal, a parked warning,
  blocked work and provider input visible. Cover dispatch before and after materialization
  and Check both by notification and by conversation key.
- Count investigations per session through the 24-hour boundary. A later Review
  needs an active Clean or Found verdict with a commit on the same card.
- Compare the transcript activity result with the existing oracle. Inspect the plan
  for both a concentrated transcript and a mix of sessions. The single-session case
  uses 10,000 entries to expose a table scan without a deadline assertion.

The eleven settlement cases failed on assertions at `b4109b0bc77618047dabdee7ed9bb835fd5f0e82`.
The concentrated transcript plan failed at `949c88087573bfedc612000514ce3675d47b2ccb`.
On `cf2bcd835533994392b440320f5de4dc4270642f` the original scale data produced
2,625 items in 929.7 ms over HTTP and 573.6 ms in the service. The two working-state
reads took 6.8 and 5.2 ms after the indexed seek, down from 194.1 and 134.5 ms.
These are individual isolated PostgreSQL observations. The probe is retired.

The following rows ran on `16f9861f306f6701a9007f4df90ea9268600c55a`.
CP-7 initially passed seven of eight. The first-list mention flush returned zero.
The unchanged class passed all eight on its verified build in `PhoneHome2`.
The resulting selection passed 614 cases. The six changed projects also built
together with analyzers enabled. No platform-specific behavior changed.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.Attention.Tests | Attention | `/*/*/(AttentionApiTests*)\|(AttentionFeedNoiseTests*)\|(AttentionLandReadTests*)\|(AttentionServiceStoreUnitTests*)\|(AttentionServiceTests*)\|(AttentionSettlementTests*)\|(CardClosedAttentionTests*)\|(TaskInputAttentionCostTests*)/*` | Slices 6, 5, 7, 8, 9 and feed contracts | all listed, 0 failed | 8 | 3 |
| CP-2 | all | tests/Antiphon.Server.Notifications.Tests | Notifications | `/*/*/(AwayDigestProjectionTests*)\|(BlockedSeatEscalationNotifierTests*)\|(BlockedTaskNotifierTests*)/*` | Blocked escalation and digests | all listed, 0 failed | 3 | 2 |
| CP-3 | all | tests/Antiphon.Tests | Core | `/*/*/(C2441UnboundReviewAttentionTests*)\|(TranscriptWorkingStateQueryTests*)\|(TranscriptHotPathQueryTests*)\|(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | Review binding, activity plans, delivery and policy guards | all listed, 0 failed | 17 | 5 |
| CP-4 | all | tests/Antiphon.Server.Persistence.Tests | Persistence | `/*/*/(AppDbContextModelTests*)\|(Phase9AttentionStoreTests*)\|(Phase9AttentionFeedStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | Attention reads and model | all listed, 0 failed | 4 | 2 |
| CP-5 | all | tests/Antiphon.Server.LandDelivery.Tests | LandDelivery | `/*/*/AgentTaskLandMonitoringTests/*` | Land and dispatch warnings | all listed, 0 failed | 1 | 3 |
| CP-6 | all | tests/Antiphon.Server.Hosting.Tests | Hosting | `/*/*/SessionQueueAbandonTests/*` | Queue abandonment | all listed, 0 failed | 1 | 3 |
| CP-7 | all | tests/Antiphon.Server.PhoneHome.Tests | PhoneHome | `/*/*/PhoneHomeOutageMentionTests/*` | Outage mentions | all listed, 0 failed | 1 | 2 |
| CP-8 | all | tests/Antiphon.Server.SessionQueue.Tests | SessionQueue | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | Phone-home drops | all listed, 0 failed | 1 | 2 |
| CP-9 | all | tests/Antiphon.Server.StandingSessions.Tests | Standing | `/*/*/StandingSessionSwitchConcurrencyTests/*` | Session switches | all listed, 0 failed | 1 | 2 |
| CP-10 | all | tests/Antiphon.Tests.Invariants | Fixture | `/*/*/TestFixtureCleanupGuardTests/*` | Fixture cleanup | all listed, 0 failed | 1 | 1 |
