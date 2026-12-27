# CARD-2802 — Wait for the answer turn

Code 81ec81ce builds on batch 34 at cba6b8331e9a51b82b159f01d6be0f4d85b32702. The card, brief and Review 25182127 N-1/N-2 supply the design. Keep FIFO delivery. Check the accepted answer in the selected transcript span after the reply watermark. Reuse the delivery grace for an undeliverable answer and warn the caller. Retire unsent corrections with the cancellation commit. Leave SessionMessageQueueService unchanged.

- V-1 reproduces the queued correction, Blocked, answer and premature completion. Restart services after acceptance, flush the queue, replay the old boundary after delivery, then check that the new report wins.
- V-2 covers immediate normal settlement and two rounds with the same answer. Only a fresh prompt may satisfy the new question.
- V-3 advances a fake clock past the delivery grace. Verify settlement, warning and no subsequent submission.
- V-4 cancels with a pending correction, relaunches the same session and checks the terminal and queue.
- R-1 covers settlement and reply, catch-up, retries, attribution, refinement, cancellation, retention and runner settlement.
- R-2 covers the parallel Antiphon.Tests repository invariants, policy, platform, mechanical contracts and layering. The invariant namespace scans the tracked tree and discovery across classes. Budget eight minutes for this row.
- R-3 covers matching impacted-classes globs, the generated impact index and a final analyzer-enabled build. No migration or assigned mutation controls.

## Performance budget

Use the existing shared PostgreSQL fixture, isolated task and session IDs, an empty temporary directory and a fake terminal. No CLI child, per-case host, sleep or live deadline is needed. Capture slot, build and execution times and fresh TRX in .antiphon/checkpoints. Provisional estimates use the Linux CARD-0731 direct build (340 seconds) and Review 25182127 (nine rows in 642 seconds). Collect one red CP-1 and one green group on CARD-2802. The caller specifies a 3600s row limit on this busy host. Keep admission separate. Run CP-1 first on the test commit and all rows on the implementation. Share the main build within the group.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | green | tests/Antiphon.Tests | answer | `/*/*/AgentTaskReplyIntegrationTests/C2802_*` | V-1, V-2, V-3, V-4 | pass | 15 | 7 |
| CP-2 | green | CP-1 | settlement | `/*/*/(AgentTaskReplyIntegrationTests*)\|(AgentTaskSettlementRaceTests*)\|(AgentTaskCatchUpSettlementTests*)\|(AgentTaskAnswerTests*)\|(AgentTaskReplyOverlayTests*)\|(AgentTaskRefineTests*)\|(AgentTaskMidTurnRefineTests*)\|(AgentTaskServiceIntegrationTests*)\|(TerminalTaskResidueTests*)\|(TaskReportTurnSelectorTests*)\|(AgentTaskCheckSweepTests*)\|(AgentTaskDispatcherPredicateTests*)\|(AgentTaskDispatcherWiringTests*)\|(DelegationReportFormatterTests*)/*` | R-1 | pass | 700 | 9 |
| CP-3 | green | CP-1 | runner | `/*/*/(BlockedReplyReportRetentionTests*)\|(RunnerTaskSettlementTests*)\|(RunnerSettlementSyncTests*)\|(ReviewEvidenceResettlementTests*)/*` | R-1 | pass | 60 | 8 |
| CP-4 | green | CP-1 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 300 | 8 |
| CP-5 | green | CP-1 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)\|(ServerGitProcessTests*)/*` | R-2, R-3 | pass | 15 | 4 |
| CP-6 | green | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-3 | pass | 2 | 3 |
| CP-7 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | pass | 1 | 3 |
| CP-8 | green | tests/Antiphon.Server.Persistence.Tests | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-3 | pass | 2 | 4 |
