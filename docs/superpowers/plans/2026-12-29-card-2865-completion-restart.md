# CARD-2865 Caller notes survive a server stop

Every end of a task that a caller must hear of leaves exactly one saved note in the same transaction. The note reaches the session that is the caller now. Before the first send, close the note if its event no longer represents the current end.

Save a TaskCompletion obligation with every reported session settlement and cancellation. Use the settlement event as identity and keep the existing snapshot, mirror-warning and transcript receipt paths. A startup query on current tasks cannot recover an earlier attempt after Reply or Retry. The sourced-result backstop has neither Blocked questions nor cancellation text. No new table, scan or migration.

## Verification

- V-1 kills a server host after PostgreSQL commits and before a queue insertion. Cover Blocked and Failed with and without a profile, Succeeded and Canceled. A new host sees one saved note keyed to the event.
- V-2 checks ordinary stop, repeated startup, and another restart after one submitted UserPrompt before confirmation. Require one queue identity and the exact transcript sequence. Record EF commands for the ordinary settle including immediate reconciliation.
- V-3 stops the caller or holds its turn open. After eight days a Blocked task's current question or earlier Completed report followed by a land conflict still has one linked Pending row with zero attempts and no receipt. On return the caller gets one prompt for that note. Only Succeeded, Failed and Canceled tasks lose an unsent completion at the seven-day deadline.
- V-4 exercises the standing caller's Fresh start through a single confirmed prompt on the new session, with and without the first queue insert.
- V-5 loses the queue insert after a dispatched unsafe cleanup failure. Require the saved Failed event and linked obligation, then one confirmed prompt. Recover dead-session failures by the same key.
- V-6 pauses the first server before the save and lets another cancel or settle the same report. Require one event, one note and one row. Lock the task before session and provider rows and check the original attempt and status under that lock.
- V-7 retries or reopens a task with an outstanding note, including an already queued row. Preserve the immutable history and close the obsolete note without sending.
- R-1 preserves the inspection warning, question identity, retained report, profile header, shared commit and non-session behavior.
- R-2 covers the matching impacted-classes globs and Final guards.

### Changes before receipt

| Between end and receipt | What the caller gets | Test (TaskCompletionRestartTests unless named) |
|---|---|---|
| Cancel or reviewer retirement waits on the runner | Other task writers can commit. The same attempt, session and status can still commit one cancellation. | Cancel_stop_allows_an_independent_task_writer (both) |
| Stop succeeds but the end save fails | The injected I/O failure propagates (HTTP 500). Lock contention returns 409. No partial note. Repeat Cancel on the still-open task to commit one end and deliver once. | Cancel_save_after_stop_uses_normal_lock_budget_and_can_be_repeated |
| Competing servers reach the save | The committed end and one note survive. | Two_servers_commit_one_end |
| Host dies after commit, before insert | Startup queues the saved event once for all six report variants. | Hard_stop_after_commit_recovers_one_prompt |
| Failure saved but insert lost | One failure report on recovery. | Post_dispatch_failure_recovers_after_queue_insert_is_lost |
| Caller stops or cannot take input during a turn | A Blocked question stays Pending even after eight days. One prompt when the caller resumes or the turn ends. | Stopped_caller_keeps_the_obligation_without_a_submission (both), Deaf_caller_gets_the_question_once_when_its_turn_finally_ends |
| Caller stays away after the task succeeds, fails or is canceled | Pending just before seven days. At seven days the row is canceled without a receipt. No prompt on return. | Finished_task_unsent_note_expires_after_seven_days (all three) |
| Fresh replaces the caller before recovery, during insert or after insert | Only the successor gets the pending report. | Fresh_start_carries_the_stopped_callers_note_to_one_confirmed_prompt (all three) |
| Task is retried and requeued | The old unsent report remains history. | Obsolete_end_is_closed_before_first_send, PreDispatchFailureDeliveryTests.Pre_dispatch_snapshot_survives_task_retry |
| Blocked task is answered and reopened | No stale question, even when already queued. A later end owns its own report. | Obsolete_end_is_closed_before_first_send, AgentTaskSettlementRaceTests.the_answer_turn_settles_the_task_and_delivers_one_done_note |
| Land sets a finished task back to Blocked while the caller is busy | After eight days the caller still gets the original completed report once plus the separate conflict notice. | Conflict_change_preserves_the_busy_callers_report (false) |
| A helper resolves a merge-back conflict while caller is busy | The original report plus an explicit update naming the owner in the helper's saved header. | Conflict_change_preserves_the_busy_callers_report (true) |
| Host stops after enqueue, after submission before confirmation, or after receipt | One queue identity, one prompt, confirmation from its transcript sequence. | Ordinary_restart_keeps_one_prompt |

### Cost of keeping an open task's note

**Observed in V-3.** Each unanswered question kept one completion notification and one linked Pending queue row through day eight. The land conflict kept the same pair for the completed report. Its separate land notice follows the request's own lifetime. The caller's return yielded one confirmed prompt per saved completion.

**Operational impact.** For N such unsent completions the scanner can keep revisiting N notifications and their N queue rows indefinitely. The rule sets no overall cap. Operators see the Blocked task in the attention list and, after the warning threshold, unconfirmed receipts grouped by task. A stopped caller does not trigger the separate aged-queue alert. Delivery confirms the note. Answering the question reopens the task and retires its stale input. Cancel or a close that ends the task supersedes the question. A still-current report becomes eligible for expiry when the task finishes, using the original note's age.

**Unknown in production.** The number of affected tasks, their wait times, retained bytes and extra scan time were not measured. The note reserves no extra execution seat. A task waiting for input can itself keep its seat while parking is disabled.

## Performance budget

Use one PostgreSQL clone per independent case. Seed only the two sessions, task and turns. One owned dotnet child per hard stop under ProcessSpawnLimit, about 0.6 seconds of launch cost per child on Windows plus runtime setup. Other new cases run in process. Use file notification and the commit interceptor, with no timing race or sleeps. Share the analyzer-enabled Final build across main rows.

The initial CP-3 produced a 74 MiB TUnit report over the 25 MiB evidence limit. CP-3 and CP-9 through CP-12 partition the same 504 cases by class and method prefix. CP-13 through CP-16 cover the four spawn-limit roster files matched by the new process limiter.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Tests | crash-red | `/*/*/TaskCompletionRestartTests/*` | V-1, V-2, V-3 | Missing durable note on unprofiled or Blocked ends | 11 | 5 |
| CP-2 | Final | tests/Antiphon.Tests | restart | `/*/*/TaskCompletionRestartTests/*` | V-1 through V-7 | One prompt per available caller | 26 | 5 |
| CP-3 | Final | CP-2 | settlement | `/*/*/(PhoneHomeRollingRunnerTests*)\|(VerificationRoundSettlementTests*)\|(BlockedReplyReportRetentionTests*)/*` | R-1 | All three classes | 103 | 12 |
| CP-4 | Final | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ServerGitProcessTests*)/*` | R-2 | Guards and Git process class | 10 | 4 |
| CP-5 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | Fixture cleanup | 1 | 3 |
| CP-6 | Final | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-2 | Both classes | 2 | 3 |
| CP-7 | Final | tests/Antiphon.Server.Persistence.Tests | store | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9AgentTaskStoreTests*)\|(Phase9AgentTaskReplyStoreTests*)/*` | R-2 | Persistence model and both changed stores | 4 | 4 |
| CP-8 | Final | CP-2 | runner | `/*/*/RunnerTaskSettlementTests/*` | R-1 | Runner settlements including unprofiled divergence | 1 | 8 |
| CP-9 | Final | CP-2 | reply-9 | `/*/*/AgentTaskReplyIntegrationTests/a*` | R-1 | Reply partition | 119 | 5 |
| CP-10 | Final | CP-2 | reply-10 | `/*/*/AgentTaskReplyIntegrationTests/(C0*)\|(C1*)\|(C2*)\|(C6*)\|(C7*)\|(Cy*)` | R-1 | Reply partition | 99 | 5 |
| CP-11 | Final | CP-2 | reply-11 | `/*/*/AgentTaskReplyIntegrationTests/C5*` | R-1 | Reply partition | 125 | 5 |
| CP-12 | Final | CP-2 | reply-12 | `/*/*/AgentTaskReplyIntegrationTests/(u*)\|(co*)\|(t*)\|(b*)\|(r*)\|(D*)\|(I*)\|(G*)\|(P*)\|(m*)\|(s*)` | R-1 | Reply partition | 58 | 5 |
| CP-13 | Final | CP-2 | roster-13 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-14 | Final | tests/Antiphon.Tests.AssemblyCensus | roster-14 | `/*/*/CheckpointLaneCensusTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-15 | Final | tests/Antiphon.SessionRunner.Tests | roster-15 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-16 | Final | tests/Antiphon.Agents.Pty.Tests | roster-16 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-17 | RepairRed | tests/Antiphon.Tests | repair-red | `/*/*/TaskCompletionRestartTests/(Ordinary*)\|(Stopped*)\|(Fresh*)\|(Post*)\|(Two*)\|(Obsolete*)` | V-2 through V-7 | Baseline costs and review regressions | 13 | 4 |
| CP-18 | RepairRed | CP-17 | retry-red | `/*/*/PreDispatchFailureDeliveryTests/Pre_dispatch_snapshot_survives_task_retry` | V-7 | Obsolete first failure | 1 | 2 |
| CP-19 | Final | CP-2 | failures | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1161_Failed*)\|(C1182*)\|(C1186*)\|(C1149_C1150_Statement_budgets*)` | V-5, R-2 | Dead-session receipt file and dispatch statement budgets | 20 | 5 |
| CP-20 | Final | CP-2 | dispatch | `/*/*/(PreDispatchFailureDeliveryTests*)\|(AgentTaskDeadSessionReconciliationTests*)\|(AgentTaskSettlementRaceTests*)/*` | V-5 through V-7 | Retry, recovery and contention | 3 | 5 |
| CP-21 | Final | CP-2 | composition | `/*/*/(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskMidTurnRefineTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | R-2 | composition regression | 4 | 7 |
| CP-22 | Final | CP-2 | receipts | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-2 | receipts regression | 2 | 4 |
| CP-23 | Final | CP-2 | queue | `/*/*/(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)/*` | R-2 | queue regression | 3 | 7 |
| CP-24 | Final | CP-2 | canary | `/*/*/CodexBootPointerCanaryTests/*` | R-2 | canary regression | 1 | 4 |
| CP-25 | Final | CP-5 | harness | `/*/*/DelegationHarnessCensusTests/*` | R-2 | harness regression | 1 | 4 |
| CP-26 | Final | CP-7 | stores | `/*/*/(Phase9ParkAndLandNotificationStoreTests*)\|(Phase9SessionMessageQueueStoreTests*)/*` | R-2 | stores regression | 2 | 4 |
| CP-27 | Final | tests/Antiphon.Server.LandDelivery.Tests | notices | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | notices regression | 4 | 7 |
| CP-28 | Final | CP-27 | watermarks | `/*/*/(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | watermarks regression | 3 | 7 |
| CP-29 | Final | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | R-2 | expectations regression | 1 | 4 |
| CP-30 | Final | tests/Antiphon.Server.ReceiptScan.Tests | scans | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)\|(ReceiptScanDestinationTests*)/*` | R-2 | scans regression | 3 | 7 |
| CP-31 | Final | tests/Antiphon.Server.DispatchConcurrency.Tests | pooled | `/*/*/DispatchConcurrencyDispatchTests/*` | R-2 | pooled regression | 1 | 4 |
| CP-32 | Final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/AttentionServiceTests/(a_b*)\|(a_c*)\|(a_d*)\|(a_f*)\|(a_h*)\|(a_k*)\|(a_l*)\|(a_m*)\|(a_n*)\|(a_p*)` | R-2 | attention partition | 82 | 4 |
| CP-33 | Final | tests/Antiphon.Server.Hosting.Tests | abandon | `/*/*/SessionQueueAbandonTests/*` | R-2 | abandon regression | 1 | 4 |
| CP-34 | Final | tests/Antiphon.Server.PhoneHome.Tests | outage | `/*/*/PhoneHomeOutageMentionTests/*` | R-2 | outage regression | 1 | 4 |
| CP-35 | Final | tests/Antiphon.Server.SessionQueue.Tests | drop | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-2 | drop regression | 1 | 4 |
| CP-36 | Final | tests/Antiphon.Server.StandingSessions.Tests | switch | `/*/*/StandingSessionSwitchConcurrencyTests/*` | R-2 | switch regression | 1 | 4 |
| CP-37 | Final | tests/Antiphon.E2E | probe | `/*/*/LandDeliveryFixtureProbeTests/*` | R-2 | probe regression | 1 | 4 |
| CP-38 | Final | CP-27 | rescan | `/*/*/AgentTaskLandNotificationRescanTests/*` | R-2 | Rescan and backoff | 1 | 3 |
| CP-39 | Final | CP-32 | attention-rest | `/*/*/AttentionServiceTests/(a_r*)\|(a_s*)\|(a_t*)\|(a_w*)\|(an*)\|(b*)\|(c*)\|(n*)\|(o*)\|(p*)\|(r*)\|(s*)\|(t*)\|(u*)` | R-2 | remaining attention cases | 91 | 4 |
| CP-40 | LastRed | tests/Antiphon.Tests | last-red | `/*/*/TaskCompletionRestartTests/(Cancel*)\|(Conflict*)\|(Fresh*)\|(Stopped*)` | V-3, V-4, V-6, V-7 | Review 5fdbdd87 stop, conflict and late insert | 10 | 4 |

CP-32 originally ran all 173 attention cases. Its 37 MiB trace exceeded the evidence limit. CP-32 and CP-39 partition those cases by method prefix.

The repair runs CP-17 and CP-18 red first, then CP-2 and CP-20 include the same cases on Final. CP-19 covers the changed dead-session receipt file and the method-scoped budget. CP-21 through CP-39 cover the remaining Linux glob matches, the changed stores and receipt destination rules. The Windows-only AgentTaskLandDeliveryE2ETests row remains on its native host.

## Positive controls

PC-1 omits the session obligation for Blocked. PC-2 omits the cancellation obligation. PC-3 restores the profile requirement on Failed and Succeeded. Each uses the exact V-1 method. The [unbound candidates](../mutations/2026-12-29-card-2865-candidates.md) await SourceLanding Mutation.
