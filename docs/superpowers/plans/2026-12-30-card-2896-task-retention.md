# CARD-2896 task retention

Base `f409c18d536cd597639b7ede9d94dc21786fa1b3`.
An old tree may go only when every tree still naming it is eligible and goes before or with it.
The reference projection includes task fields and task-owned records with readers that still use their targets.
Finished history whose consumers tolerate absent tasks does not seed protection.

## Verification design

- V-1 covers the 181-day Review subject and a reopen at transaction admission. CP-1 is the pre-fix witness.
- V-2 covers anchored and unanchored chains and cycles, including one root per discovery page.
- V-3 measures 20,000 actual PostgreSQL tasks and real deletes. Four sweeps finish within 30 seconds in total. Every transaction is within 200 ms, and a lock sample at the first commit checks for relation locks that block unrelated writers.
- V-4 covers a retained legacy Review with its landing subject recorded only in the active stage outcome. The superseded subject is deleted and both historical ledger rows remain. CP-16 is the pre-fix witness.
- V-5 covers the authorized landing subject of an unbound Final Review with usable evidence in its stored report. An unrelated subject outside the Review card expires. CP-17 is the pre-fix witness.
- R-1 covers the existing retention, queue, runtime, and landing callers in the named classes.
- R-2 covers the model and repository invariants, plus the impact index and one analyzer-enabled build of the retention test project after the ordinary rows.

The seven positive controls and their exact method filters are specified in the [unbound mutation candidate](../mutations/2026-12-30-card-2896-task-retention.md). Ordinary verification uses the restored implementation.

Each changed case starts zero child processes, seeds rows in an isolated schema, and shares the assembly PostgreSQL setup.
No class has unbounded impact. One discovery page can pull in its incoming dependency closure to delete it atomically.
The unchanged per-sweep scan cap still limits candidate discovery. The timed control includes 200 committed delete transactions over four sweeps.
The Final rows estimate 56 minutes of combined build and test time before slot admission or native output reuse. No full Unit lane is selected.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | `tests/Antiphon.Server.DataRetention.Tests` | pre-fix | `/*/*/CompletionNoteRetentionTests/Only_trees_reachable_from_retained_tasks_survive` | V-1, V-2 | 4 assertion failures on selection or survivors | 4 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | S6 | `tests/Antiphon.Server.DataRetention.Tests` | retention | `/*/*/(CompletionNoteRetentionTests*)\|(DataRetentionServiceTests*)\|(DataRetentionPolicyTests*)\|(C394DuplicateQueueRowRetentionTests*)\|(ChannelOutboundRetentionTests*)/*` | V-1, V-2, V-3, V-4, V-5, R-1 | named classes, 0 failed | 8 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | S6 | `tests/Antiphon.Server.Persistence.Tests` | persistence | `/*/*/(Phase9DataRetentionStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(RetentionEvidenceOwnerQueryTests*)/*` | R-1, R-2 | named classes, 0 failed | 4 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | S6 | `tests/Antiphon.Server.Channels.Tests` | channels | `/*/*/ChannelInboundRecoveryTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | S6 | `tests/Antiphon.Server.ContextCompaction.Tests` | context-compaction | `/*/*/CheckCompactionRecoveryPersistenceTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | S6 | `tests/Antiphon.Server.LandDelivery.Tests` | land-delivery | `/*/*/AgentTaskLandReceiptTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | S6 | `tests/Antiphon.Server.PostLandMutation.Tests` | post-land-mutation | `/*/*/PostLandMutationDeliveryTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | S6 | `tests/Antiphon.Server.Quotas.Tests` | quotas | `/*/*/SubscriptionUsageMonitorTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | S6 | `tests/Antiphon.Server.SessionQueue.Tests` | session-queue | `/*/*/C2878PruneTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | S6 | `tests/Antiphon.Server.Sessions.Tests` | sessions | `/*/*/(SessionRuntimeActionDeferralTests*)\|(SessionRuntimeActionRecoveryTests*)\|(SessionRuntimeActionTests*)\|(SessionStateWarmupTests*)\|(WorkingTranscriptRecoveryTests*)/*` | R-1 | named classes, 0 failed | 5 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | S6 | `tests/Antiphon.Server.StandingSessions.Tests` | standing-sessions | `/*/*/StandingResumeReceiptReadinessTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | S6 | `tests/Antiphon.Server.TaskParking.Tests` | task-parking | `/*/*/TaskSupervisionReceiptTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | S6 | `tests/Antiphon.Server.WorktreeCleanup.Tests` | worktree-cleanup | `/*/*/WorktreeResidueCandidateRowTests/*` | R-1 | named classes, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | S6 | `tests/Antiphon.Tests` | callers-and-policy | `/*/*/(CallerWakeTests*)\|(BlockedReplyReportRetentionTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1, R-2 | named classes, 0 failed | 11 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | S6 | `tests/Antiphon.Tests.Invariants` | impact-and-cleanup | `/*/*/(DerivedImpactIndexInvariantTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | named classes, 0 failed | 2 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | S3 | `tests/Antiphon.Server.DataRetention.Tests` | ledger-pre-fix | `/*/*/CompletionNoteRetentionTests/A_retained_legacy_review_keeps_its_persisted_landing_subject` | V-4 | 1 assertion failure on preview | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-17 | S5 | `tests/Antiphon.Server.DataRetention.Tests` | report-pre-fix | `/*/*/CompletionNoteRetentionTests/A_recoverable_stored_review_report_keeps_only_its_authorized_subject` | V-5 | 1 assertion failure on preview | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-18 | S6 | `tests/Antiphon.Server.ReviewEvidence.Tests` | review-recovery | `/*/*/(ReviewEvidenceParserTests*)\|(ReviewEvidenceRecoveryTests*)/*` | V-5, R-1 | named classes, 0 failed | 2 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
