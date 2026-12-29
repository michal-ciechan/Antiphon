# Cold evidence fixtures and capacity lock order

[Investigation](../../investigations/2026-12-28-old-cards-d.md) at task base `4f6a87ebbdac3653da7c550c8e4a2baefd929f2f`. Use the assigned checkout and head-mode checkpoints. Each red group runs on its test commit. Run Final with analyzers on, sharing each project build.

## Verification design

- V-1 (CARD-1214). Compare both entries of a two-blob tree at one commit in an owned complete repository and through a shared clone of its cold partial clone. Prove both objects absent before borrowing. Size the whole tree, including outside evidence. Keep the original anchor, inventory oracle and all eight historical anchored tests.
- V-2. For an absent object and a successful Git response with an invalid size, require evidence-diff to return 2, identify the object and omit a success summary. Preserve the policy and all four evidence classes.
- V-3 (CARD-1600). Adapt W-1 and W-2 from the October draft at `92ea682d` to the current split assemblies. Exercise quota with and without the runtime fence, and a real 503 capacity wall through turn end. Hold a task row while the dirty save tries to commit, observe the waiter and complete the competing provider acquisition. Require both paths to finish without abort, no advisory key in the waiter and the exact persisted task and superseded wait. The older session-limit example now blocks for quota.
- V-4. Hold the fenced session instead of the task to expose the session/provider edge. With no wait row, probe session NOWAIT while the fenced save waits for the task (W-3). Use the shared test Postgres with one isolated schema per argument, the existing bounded lock probe and no new sleeps. Preserve the transaction and identity predicates.
- R-1. Inspect fresh TRX membership and build provenance, check the OS branches and impacted globs, run evidence-diff from the full base and require a clean merge-tree against fetched master.

- R-2. Keep the existing lock probes, quota and wall dispatch, capacity service, routing, claim and fenced settlement callers from the earlier design. The current store port owns the task and optional runtime fence locks in the same transaction as the provider acquisition. The empty kinds loop still takes no provider lock. Check the session lock sites and preserve the attempt, status, concurrency token and generation checks.
- R-3. Run the policy, mechanical control, platform, layering, cleanup and nightly guards.
- R-4. AppDbContext changes select the migration and persistence model rows including the downgrade scan. Use the matching glob rows of `tests/impacted-classes.json` and their migration selectors. There is no schema change. The wider reader index and the full Unit lane belong to qualification.

## Performance budget

The release assembly uses the Git-only limiter and the existing bounded Git helper. Use a local filtered transfer, no historical checkout. Shared setup is the existing Git object store. Only the cold witness needs a private origin. The old 41-case Linux selection took about 190 seconds, with eight failures. Provisional estimates below include cold builds. Retain timing, build and TRX evidence under `.antiphon/checkpoints/` and compare with the next rc under CARD-1404. No timeout changes.

The five PostgreSQL arguments took 19.4 seconds of test wall time on the red build, including four intentional deadlocks. Test host startup and teardown took 19 and 12.5 seconds. Reuse the serial capacity fixture and the shared database template. Keep separate assembly builds, one at a time. The phase estimates are provisional and include initial compilation. The 30-minute investigation threshold applies to measured selections and runs.

The [CARD-1600 repair](2026-12-29-card-1600-settlement-repair.md) defines V-5 through V-7, R-5 and red CP-15.
The additional Final rows cover the four writers, the reset and pickup fixtures, and the input delivery
and Codex boot globs. Run CP-7,8,16–18 together, CP-4–6,19–24,25 together and CP-3,9–14,26 together.
Each project has one analyzer-enabled build. Estimates include the earlier cold costs above.
The remaining derived reader index belongs to qualification.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | git-red | tests/Antiphon.Tests.Release | cold | `/*/*/(EvidenceGitFixtureTests*)\|(EvidenceDiffGuardTests*)/(Anchored_fixture_reads_the_complete_tree_from_a_cold_partial_clone*)\|(Refuses_unverifiable_ranges_and_objects*)` | V-1, V-2 | Cold fixtures and missing diagnostic fail | 3 | 5 | |
| CP-2 | lock-red | tests/Antiphon.Server.CapacityAdmission.Tests | overlap | `/*/*/CapacityLockOrderTests/C1600_settlement_and_row_holder_complete_without_deadlock` | V-3, V-4 | Four cycles and one session assertion fail | 5 | 8 | |
| CP-3 | final | tests/Antiphon.Tests.Release | evidence | `/*/*/(EvidenceGitFixtureTests*)\|(EvidenceApprovedFixtureGuardTests*)\|(EvidenceDeletionGuardTests*)\|(EvidenceDiffGuardTests*)\|(EvidenceSupplementalDeletionGuardTests*)/*` | V-1, V-2 | All pass | 46 | 6 | |
| CP-4 | final | tests/Antiphon.Server.CapacityAdmission.Tests | settle | `/*/*/(CapacityLockOrderTests*)\|(ProviderQuotaRefusalAcceptanceTests*)\|(WallRerouteDispatchTests*)/*` | V-3, V-4, R-2 | All pass | 60 | 6 | |
| CP-5 | final | tests/Antiphon.Server.CapacityRecovery.Tests | unit | `/*/*/CapacityRecoveryServiceUnitTests/*` | R-2 | All pass | 1 | 2 | |
| CP-6 | final | tests/Antiphon.Server.Routing.Tests | wall | `/*/*/ComplexityWallRerouteTests/*` | R-2 | All pass | 11 | 2 | |
| CP-7 | final | tests/Antiphon.Tests | fences-and-guards | `/*/*/(AgentTaskCatchUpSettlementTests*)\|(SessionRuntimeActionRecoveryTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(RunnerDefaultMigrationTests*)\|(TestDbFixtureLifecycleTests*)/*` | R-2, R-3, R-4 | All pass | 13 | 6 | |
| CP-8 | final | CP-7 | claim | `/*/*/AgentTaskDispatchBaseGuardTests/(Stale_claim_preserves_capacity_grant_for_the_fresh_inspection*)\|(C508_GuardRefMismatchWarnedOnce*)\|(C540_ClaimRollbackHasNoCollapsedIntent*)\|(C540_ClaimRollbackKeepsLaterQueuedTaskCustody*)` | R-2 | All pass | 11 | 2 | |
| CP-9 | final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(AdditiveMigrationRuleWitnessTests*)/*` | R-3, R-4 | All pass | 2 | 1 | |
| CP-10 | final | tests/Antiphon.Tests.Scripts | nightly | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(ImpactedClassesSelectorTests*)/*` | R-3, R-4 | All pass | 3 | 2 | |
| CP-11 | final | tests/Antiphon.Migrations.Tests | migrations | `/*/*/(BaselineEquivalenceTests*)\|(DatabaseReleaseMigrationTests*)\|(HostLoadPendingEventsMigrationTests*)\|(LegacyMigrationChainTests*)\|(MigrationTargetModelTests*)\|(MigrationWindowGuardTests*)\|(WholeMigrationHistoryTests*)/*` | R-4 | All pass | 7 | 3 | |
| CP-12 | final | tests/Antiphon.Server.Persistence.Tests | models | `/*/*/(AppDbContextModelTests*)\|(Phase9CapacityRecoveryStoreTests*)\|(ReviewLearnMergedAtMigrationTests*)\|(ReviewOutboxSchemaTests*)\|(ReviewTriggerCoverageStoreTests*)\|(ReviewTriggerStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-4 | All pass | 7 | 2 | |
| CP-13 | final | tests/Antiphon.Messaging.Tests | inbox | `/*/*/InboxConversationMigrationTests/*` | R-4 | All pass | 1 | 1 | |
| CP-14 | final | tests/Antiphon.Server.AgentTui.Tests | agent-migration | `/*/*/AgentTuiSecretMigrationPolicyTests/*` | R-4 | All pass | 1 | 1 | |
| CP-16 | final | CP-7 | repair | `/*/*/(SettlementLockOrderTests*)\|(RunnerRetireServiceUnitTests*)\|(RunnerRetireJobUnitTests*)\|(RunnerRetireJobTests*)\|(GitHubReviewPickupAdmissionTests*)/*` | V-5, V-6, V-7, V-8, V-9, R-5, R-6 | All pass | 17 | 5 | |
| CP-17 | final | CP-7 | delivery | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | R-5 | All pass | 5 | 4 | |
| CP-18 | final | CP-7 | canary | `/*/*/CodexBootPointerCanaryTests/*` | R-5 | All pass | 1 | 3 | |
| CP-19 | final | tests/Antiphon.Server.StandingSessions.Tests | start | `/*/*/(AgentControlServiceIntegrationTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | R-5 | All pass | 2 | 4 | |
| CP-20 | final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/AttentionServiceTests/*` | R-5 | All pass | 1 | 2 | |
| CP-21 | final | tests/Antiphon.Server.PhoneHome.Tests | retire | `/*/*/(PhoneHomeOutageMentionTests*)\|(PhoneHomeRunnerRetirementCycleTests*)/*` | R-5 | All pass | 2 | 3 | |
| CP-22 | final | tests/Antiphon.Server.SessionQueue.Tests | queue | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-5 | All pass | 1 | 2 | |
| CP-23 | final | tests/Antiphon.Server.Hosting.Tests | abandon | `/*/*/SessionQueueAbandonTests/*` | R-5 | All pass | 1 | 3 | |
| CP-24 | final | CP-4 | adopt-policy | `/*/*/ApiErrorRecoveryPolicyTests/*` | R-5 | All pass | 1 | 2 | |
| CP-25 | final | CP-5 | adopt | `/*/*/ApiErrorRecoveryServiceTests/*` | R-5 | All pass | 1 | 3 | |
| CP-26 | final | CP-12 | stores | `/*/*/(Phase9AgentControlStoreTests*)\|(Phase9RunnerRetireStoreTests*)\|(ApiErrorRecoveryStoreTests*)/*` | R-5 | All pass | 3 | 2 | |
| CP-28 | final | CP-12 | row-locks | `/*/*/TransactionPortsTests/*` | R-6 | All pass | 1 | 1 | |

## Mutation handoff

Pending method-scoped SourceLanding controls. PC-1 remove the anchor fetch and expect the cold comparison to fail. PC-2a omit the object ID on cat-file failure and PC-2b return zero on malformed size. Both must fail `EvidenceDiffGuardTests/Refuses_unverifiable_ranges_and_objects`.

PC-2c omit the unreadable tree object ID and expect `EvidenceSupplementalDeletionGuardTests/Refuses_nonrecoverable_deleted_blob` to fail. PC-3 (W-1) defer the supersede row lock until after the provider. PC-4a (W-3) lock the session first on the standalone fenced save. PC-4b omit only the session pre-lock before the provider. Use `CapacityLockOrderTests/C1600_settlement_and_row_holder_complete_without_deadlock` for each, expecting the task cycle, session NOWAIT refusal and session cycle respectively. The earlier S1 cancel/retry combined controls also need the pre-lock removed to expose the inversion.
