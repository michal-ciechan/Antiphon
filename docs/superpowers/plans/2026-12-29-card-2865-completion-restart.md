# CARD-2865 Caller notes survive a server stop

Every end of a task that a caller must hear of leaves exactly one saved note in the same transaction. The note reaches the session that is the caller now. Before the first send, close the note if its event no longer represents the current end.

Save a TaskCompletion obligation with every reported session settlement and cancellation. Use the settlement event as identity and keep the existing snapshot, mirror-warning and transcript receipt paths. A startup query on current tasks cannot recover an earlier attempt after Reply or Retry. The sourced-result backstop has neither Blocked questions nor cancellation text. No new table, scan or migration.

## What changed since review 3

Review 3 covered `07b13e5cdc`. The table covers the later expiry fix and the repairs carried from `7eea3fb248`. Unqualified methods belong to `TaskCompletionRestartTests`. The scenario names below are arguments to `Retirement_preserves_the_live_run`.

| Rule | Where | Regression witness | What remains unproven |
|---|---|---|---|
| An unsent question or report stays due while its task is Blocked, and the original seven-day deadline applies to finished tasks. | `AgentTaskLandNotificationService.IsTerminalAsync` | `Stopped_caller_keeps_the_obligation_without_a_submission`, `Deaf_caller_gets_the_question_once_when_its_turn_finally_ends`, `Conflict_change_preserves_the_busy_callers_report`, `Finished_task_unsent_note_expires_after_seven_days` | Retained volume and scan cost at production scale |
| Every obsolete unsent end emits one warning identifying its task, event and notification. | `SessionMessageQueueService.CloseObsoleteEnd` | `Obsolete_end_is_closed_before_first_send` | Log ingestion and alerting outside the host |
| A failure receipt must reference the task's Failed event. | `LandNotificationStore.CurrentEnds`, fixture `LandReceiptFixture.SeedDeliveryFailureAsync` | `AgentTaskLandQueuedReceiptTests.C641_Other_notification_kinds_keep_UserPrompt_contract` and `VerificationRoundDeliveryTests.C544_KindAwareDistillation` fail with a relabeled outcome | Historical rows with missing or corrupt events |
| After retiring a pending row, flush rereads survivors under the caller gate and yields if the caller became busy. | `SessionMessageQueueService.DeliverNextLockedAsync` | `two live`, `only obsolete`, `busy`, and `BlockedTaskParkDeliveryTests.C1065_ParkedReviewReplyBindsFreshEvidence` | Fairness under sustained concurrent arrivals |
| Flush excludes stale members before composing and discards held spill state if a task reopens during the claim. | `DeliverNextPassLockedAsync` and `RetireObsoleteEndsAsync` | `spill head` and `spill second` locally and remotely, plus `spill second remote at claim` | Live runner transport and arbitrary filesystem failures |
| Send Now and receipt scanning wake the caller after retirement. | `SessionMessageQueueService.SendNowAsync` and `AgentTaskLandNotificationService.ReconcileAsync` | `send now` and `scan` observe the wake and explicitly flush it | Scheduling latency and process death after wake publication |
| A competing first sender must still own pending, unattempted queue rows after locking the tasks in order. | `SessionMessageQueueStore.LockObsoleteEndsAsync` | `two servers` | Other database interleavings and multi-host failover |
| The crash probe starts in the assembly that registers its worker. | `TestWorkerModes` and `CrashWorkerProcess.Prepare` | `TestDbFixtureLifecycleTests.Worker_mode_list_names_every_owned_child_worker` and `Hard_stop_after_commit_recovers_one_prompt` | Power loss, database failure and simultaneous runner death |

The busy case already passed before recomposition and guards against sending too early. The registry change adapts the probe to the split assemblies. Neither is an additional observed product failure.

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

Run the carried tree once with `--after Final --analyzers` and `TUNIT_DISABLE_JSON_REPORT=true`. CP-1, CP-17, CP-18 and CP-40 record pre-fix steps from the original work. Their cases run on this tree in CP-2 and CP-123. The three former CP-3 classes now span CP-3, CP-8 and CP-41 and must still supply at least 103 results together. CP-4 and CP-25 share the policy and layering checks. CP-5 covers fixture cleanup and harness census. CP-19 and CP-45 through CP-49 partition the full recovery class. CP-32 and CP-39 retain the attention split after a 37 MiB trace.

The Final selection combines direct service references, uncapped readers for the three service files, the task diff's impact filters and the repository invariant selector. Test moves can affect every repository census, including linked tests outside the changed projects. Run the selector's 21 namespace rows at an estimated three to four minutes per project, including CP-5 for the entire invariant namespace and CP-118 for the remaining checkout warmup class. The estimates are provisional budgets, with 122 rows sharing 65 project builds. Record wall and slot time separately in the checkpoint report. This aggregate exceeds the 30-minute performance investigation threshold. Keep individual batches bounded and retain the timings for Debug.

### Native and opt-in cases

| Project under tests/ | Separate filter | Requirement |
|---|---|---|
| Antiphon.Agents.Pty.Tests | `/*/*/(ClaudeVerifiedDeliveryTests*)\|(FakeClaudeContractTests*)/*` | Windows |
| Antiphon.Server.InstructionBundles.Tests | `/*/*/DelegateLaunchArgvIntegrityTests/*` | Windows |
| Antiphon.Server.Sessions.Tests | `/*/*/(AgentSessionServiceIntegrationTests*)\|(SessionMessageQueueGrokPtyIntegrationTests*)\|(SessionMessageQueuePtyIntegrationTests*)\|(SessionQueueReceiptPlumbingTests*)/*` | Windows |
| Antiphon.Tests.Tui | `/*/*/(DelegationBriefCeilingPtyTests*)\|(GrokDelegateEndToEndTests*)\|(GrokSignInRuntimeTests*)/*` | Windows |
| Antiphon.E2E | `/*/*/AgentTaskLandDeliveryE2ETests/*` and `/*/*/DispatchBaseWarningDeliveryE2ETests/(C540_PreTypingCrashRecoversWarnings*)` | Windows |
| Antiphon.Tests | `/*/*/GrokRulesCompactionAcceptanceTests/*` | Windows headed endurance opt-in |
| Antiphon.E2E | `/*/*/OutputDistillationApplyCanaryTests/*` | Windows headed opt-in |
| Antiphon.E2E | `/*/*/DelegationSequencingE2ETests/*` | CP-37 selects this headed canary. Only a real opt-in run can credit it. |

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Tests | crash-red | `/*/*/TaskCompletionRestartTests/*` | V-1, V-2, V-3 | Missing durable note on unprofiled or Blocked ends | 11 | 5 |
| CP-2 | Final | tests/Antiphon.Tests | restart | `/*/*/TaskCompletionRestartTests/*` | V-1 through V-7 | One prompt per available caller | 41 | 5 |
| CP-3 | Final | CP-2 | settlement | `/*/*/BlockedReplyReportRetentionTests/*` | R-1 | Retained reports | 1 | 12 |
| CP-4 | Final | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(ServerGitProcessTests*)/*` | R-2 | Policy and Git process guards | 4 | 4 |
| CP-5 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 89 | 3 |
| CP-6 | Final | tests/Antiphon.Server.Git.Tests | git | `/*/*/GitIndexLockTests/*` | R-2 | All listed classes | 1 | 3 |
| CP-7 | Final | tests/Antiphon.Server.Persistence.Tests | store | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9AgentTaskStoreTests*)\|(Phase9AgentTaskReplyStoreTests*)/*` | R-2 | Persistence model and both changed stores | 4 | 4 |
| CP-8 | Final | tests/Antiphon.Server.RunnerSettlement.Tests | runner | `/*/*/(RunnerTaskSettlementTests*)\|(PhoneHomeRollingRunnerTests*)\|(DelegateBranchDeliveryTests*)/*` | R-1 | Runner and phone-home settlement and branch delivery | 3 | 8 |
| CP-9 | Final | CP-2 | reply-9 | `/*/*/AgentTaskReplyIntegrationTests/a*` | R-1 | Reply partition | 119 | 5 |
| CP-10 | Final | CP-2 | reply-10 | `/*/*/AgentTaskReplyIntegrationTests/(C0*)\|(C1*)\|(C2*)\|(C6*)\|(C7*)\|(Cy*)` | R-1 | Reply partition | 99 | 5 |
| CP-11 | Final | CP-2 | reply-11 | `/*/*/AgentTaskReplyIntegrationTests/C5*` | R-1 | Reply partition | 125 | 5 |
| CP-12 | Final | CP-2 | reply-12 | `/*/*/AgentTaskReplyIntegrationTests/(u*)\|(co*)\|(t*)\|(b*)\|(r*)\|(D*)\|(I*)\|(G*)\|(P*)\|(m*)\|(s*)` | R-1 | Reply partition | 58 | 5 |
| CP-13 | Final | CP-2 | roster-13 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-14 | Final | tests/Antiphon.Tests.AssemblyCensus | roster-14 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 6 | 3 |
| CP-15 | Final | tests/Antiphon.SessionRunner.Tests | roster-15 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-16 | Final | tests/Antiphon.Agents.Pty.Tests | roster-16 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-17 | RepairRed | tests/Antiphon.Tests | repair-red | `/*/*/TaskCompletionRestartTests/(Ordinary*)\|(Stopped*)\|(Fresh*)\|(Post*)\|(Two*)\|(Obsolete*)` | V-2 through V-7 | Baseline costs and review regressions | 13 | 4 |
| CP-18 | RepairRed | tests/Antiphon.Server.DispatchPipeline.Tests | retry-red | `/*/*/PreDispatchFailureDeliveryTests/Pre_dispatch_snapshot_survives_task_retry` | V-7 | Obsolete first failure | 1 | 2 |
| CP-19 | Final | CP-2 | failures | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1161_Failed*)\|(C1182*)\|(C1186*)\|(C1149_C1150_Statement_budgets*)` | V-5, R-2 | Dead-session receipt file and dispatch statement budgets | 20 | 5 |
| CP-20 | Final | CP-2 | dispatch | `/*/*/(AgentTaskDeadSessionReconciliationTests*)\|(AgentTaskSettlementRaceTests*)/*` | V-5 through V-7 | Recovery and contention | 2 | 5 |
| CP-21 | Final | CP-2 | composition | `/*/*/(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(AgentTaskMidTurnRefineTests*)/*` | R-2 | All listed classes | 3 | 7 |
| CP-22 | Final | tests/Antiphon.Server.LandPublication.Tests | receipts | `/*/*/AgentTaskLandNotificationRecoveryTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-23 | Final | tests/Antiphon.Server.Sessions.Tests | queue | `/*/*/(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)/*` | R-2 | All listed classes | 2 | 7 |
| CP-24 | Final | CP-2 | canary | `/*/*/CodexBootPointerCanaryTests/*` | R-2 | canary regression | 1 | 4 |
| CP-25 | Final | CP-2 | harness | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 41 | 4 |
| CP-26 | Final | CP-7 | stores | `/*/*/(Phase9ParkAndLandNotificationStoreTests*)\|(Phase9SessionMessageQueueStoreTests*)/*` | R-2 | stores regression | 2 | 4 |
| CP-27 | Final | tests/Antiphon.Server.LandDelivery.Tests | notices | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-2 | notices regression | 4 | 7 |
| CP-28 | Final | CP-27 | watermarks | `/*/*/(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-2 | watermarks regression | 3 | 7 |
| CP-29 | Final | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | R-2 | expectations regression | 1 | 4 |
| CP-30 | Final | tests/Antiphon.Server.ReceiptScan.Tests | scans | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(ReceiptScanDestinationTests*)/*` | R-2 | All listed classes | 4 | 7 |
| CP-31 | Final | tests/Antiphon.Server.DispatchConcurrency.Tests | pooled | `/*/*/DispatchConcurrencyDispatchTests/*` | R-2 | pooled regression | 1 | 4 |
| CP-32 | Final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/AttentionServiceTests/(a_b*)\|(a_c*)\|(a_d*)\|(a_f*)\|(a_h*)\|(a_k*)\|(a_l*)\|(a_m*)\|(a_n*)\|(a_p*)` | R-2 | attention partition | 82 | 4 |
| CP-33 | Final | tests/Antiphon.Server.Hosting.Tests | abandon | `/*/*/SessionQueueAbandonTests/*` | R-2 | abandon regression | 1 | 4 |
| CP-34 | Final | tests/Antiphon.Server.PhoneHome.Tests | outage | `/*/*/PhoneHomeOutageMentionTests/*` | R-2 | outage regression | 1 | 4 |
| CP-35 | Final | tests/Antiphon.Server.SessionQueue.Tests | drop | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-2 | drop regression | 1 | 4 |
| CP-36 | Final | tests/Antiphon.Server.StandingSessions.Tests | switch | `/*/*/StandingSessionSwitchConcurrencyTests/*` | R-2 | switch regression | 1 | 4 |
| CP-37 | Final | tests/Antiphon.E2E | probe | `/*/*/(DelegationSequencingE2ETests*)\|(LandDeliveryFixtureProbeTests*)/*` | R-2 | probe regression | 1 | 4 |
| CP-38 | Final | CP-27 | rescan | `/*/*/AgentTaskLandNotificationRescanTests/*` | R-2 | Rescan and backoff | 1 | 3 |
| CP-39 | Final | CP-32 | attention-rest | `/*/*/AttentionServiceTests/(a_r*)\|(a_s*)\|(a_t*)\|(a_w*)\|(an*)\|(b*)\|(c*)\|(n*)\|(o*)\|(p*)\|(r*)\|(s*)\|(t*)\|(u*)` | R-2 | remaining attention cases | 91 | 4 |
| CP-40 | LastRed | tests/Antiphon.Tests | last-red | `/*/*/TaskCompletionRestartTests/(Cancel*)\|(Conflict*)\|(Fresh*)\|(Stopped*)` | V-3, V-4, V-6, V-7 | Review 5fdbdd87 stop, conflict and late insert | 10 | 4 |
| CP-41 | Final | tests/Antiphon.Server.ReviewEvidence.Tests | callers-41 | `/*/*/(VerificationRoundSettlementTests*)\|(VerificationRoundDeliveryTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-42 | Final | CP-27 | callers-42 | `/*/*/(AgentTaskLandQueuedReceiptTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-43 | Final | tests/Antiphon.Server.TaskParking.Tests | callers-43 | `/*/*/BlockedTaskParkDeliveryTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-44 | Final | tests/Antiphon.Tests.Tui | callers-44 | `/*/*/(CodexCliObservationGapTests*)\|(CodexCliObservationTests*)\|(GrokDeliveryShapeTests*)\|(PtyDeliveryCeilingsTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-45 | Final | CP-2 | recovery-45 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_A*)\|(C1149_H*)\|(C1149_L*)\|(C1149_Ch*)\|(C1149_D*)\|(C1149_N*)\|(C1149_F*)\|(C1149_Ca*)\|(C1149_U*)\|(C1149_W*)\|(C1149_C1150_W*)\|(C1151*)\|(C1161_D*)\|(C1161_O*)` | R-2 | Remaining dispatch cases | 14 | 5 |
| CP-46 | Final | CP-2 | recovery-46 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1150*)\|(C1153*)` | R-2 | Remaining dispatch cases | 2 | 5 |
| CP-47 | Final | CP-2 | recovery-47 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C12*)\|(C15*)\|(Brief*)\|(Queue*)\|(C21*)\|(C24*)\|(C25*)` | R-2 | Remaining dispatch cases | 7 | 5 |
| CP-48 | Final | CP-2 | recovery-48 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C275*)\|(C276*)\|(C2790*)` | R-2 | Remaining dispatch cases | 3 | 5 |
| CP-49 | Final | CP-2 | recovery-49 | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C2792*)\|(C2796*)\|(C28*)` | R-2 | Remaining dispatch cases | 3 | 5 |
| CP-50 | Final | CP-16 | invariants-50 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 5 | 3 |
| CP-51 | Final | CP-37 | invariants-51 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-52 | Final | tests/Antiphon.GitInProcess.Tests | invariants-52 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-53 | Final | tests/Antiphon.MarkdownPdf.Tests | invariants-53 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-54 | Final | tests/Antiphon.Messaging.Tests | invariants-54 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-55 | Final | tests/Antiphon.PtyHost.Tests | invariants-55 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-56 | Final | tests/Antiphon.Resilience.Tests | invariants-56 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-57 | Final | tests/Antiphon.Server.DesktopLegacyRelease.Tests | invariants-57 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-58 | Final | CP-6 | invariants-58 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-59 | Final | CP-34 | invariants-59 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-60 | Final | CP-8 | invariants-60 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-61 | Final | tests/Antiphon.Server.TaskCommits.Tests | invariants-61 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-62 | Final | tests/Antiphon.ServerStack.Tests | invariants-62 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 4 | 3 |
| CP-63 | Final | CP-15 | invariants-63 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 2 | 3 |
| CP-64 | Final | tests/Antiphon.TestHarness.Tests | invariants-64 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-65 | Final | tests/Antiphon.Tests.Release | invariants-65 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-66 | Final | tests/Antiphon.Tests.Scripts | invariants-66 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 2 | 3 |
| CP-67 | Final | CP-44 | invariants-67 | `/*/*.Invariants/*/*` | R-2 | Repository invariants | 1 | 3 |
| CP-68 | Final | tests/Antiphon.Analyzers.Tests | callers-68 | `/*/*/(CodexBoundaryAnalyzerTests*)\|(DelegationHarnessAnalyzerTests*)\|(HerdrBoundaryAnalyzerTests*)\|(SpecialistRoleAnalyzerTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(WorkspaceAdmissionPolicyAnalyzerTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-69 | Final | tests/Antiphon.Server.AgentInstructions.Tests | callers-69 | `/*/*/(ProviderContractCatalogTests*)\|(StandingAgentHoldCreateTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-70 | Final | tests/Antiphon.Server.ApiKeys.Tests | callers-70 | `/*/*/(AgentLaunchEnvTests*)\|(LaunchEnvLayersIntegrationTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-71 | Final | tests/Antiphon.Server.ApiSettings.Tests | callers-71 | `/*/*/SettingOverridesApiTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-72 | Final | tests/Antiphon.Server.BootWatch.Tests | callers-72 | `/*/*/(BootLivenessProbeScopeTests*)\|(BootStallDetectionTests*)\|(BootWedgeRelaunchParityTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-73 | Final | tests/Antiphon.Server.CapacityAdmission.Tests | callers-73 | `/*/*/(CapacityAdmissionLifecycleTests*)\|(CapacityLockOrderTests*)\|(PoolProviderProjectionStampTests*)\|(PostClaimCallerNoteTests*)\|(ProviderQuotaRefusalAcceptanceTests*)\|(ReceiptFailureDeliveryTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-74 | Final | tests/Antiphon.Server.CapacityRecovery.Tests | callers-74 | `/*/*/(CapacityObsoleteQueueTests*)\|(CapacityRecoveryRefusalTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-75 | Final | tests/Antiphon.Server.Cards.Tests | callers-75 | `/*/*/(BoardServiceIntegrationTests*)\|(CardCorrectionIntegrationTests*)\|(ScheduleCardActionTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-76 | Final | tests/Antiphon.Server.Channels.Tests | callers-76 | `/*/*/(AgentChannelServiceIntegrationTests*)\|(ChannelBridgeServiceUnitTests*)\|(ChannelBridgeTests*)\|(ChannelPromptCorrelationTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-77 | Final | tests/Antiphon.Server.ContextCompaction.Tests | callers-77 | `/*/*/(CheckCompactionAutomaticRestartTests*)\|(CheckCompactionContinuationUnitTests*)\|(CheckCompactionReceiptTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-78 | Final | tests/Antiphon.Server.DataRetention.Tests | callers-78 | `/*/*/(C0747QueueRowExpiryTests*)\|(DataRetentionServiceTests*)\|(LandNoteExpirySweepUnitTests*)\|(LogRetentionTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-79 | Final | CP-31 | callers-79 | `/*/*/(AgentTaskConcurrencyLimitTests*)\|(DesktopLaunchMemoryAdmissionTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-80 | Final | CP-29 | callers-80 | `/*/*/ExpectationNoteDebtTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-81 | Final | tests/Antiphon.Server.Herdr.Tests | callers-81 | `/*/*/(HerdrAlwaysOnChannelParityTests*)\|(HerdrPaneDisposalApplicationTests*)\|(HerdrStatusCorroborationUnitTests*)\|(HerdrStatusDisagreementTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-82 | Final | CP-33 | callers-82 | `/*/*/(EfCompiledQueryCacheTests*)\|(EfProductionClockQueryTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-83 | Final | tests/Antiphon.Server.InstructionBundles.Tests | callers-83 | `/*/*/(DelegateBundleLaunchTests*)\|(DelegationReportFormatterTests*)\|(RefocusBriefIdentityTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-84 | Final | tests/Antiphon.Server.LandCleanup.Tests | callers-84 | `/*/*/(AgentTaskLandPersistenceFailureTests*)\|(AgentTaskWorktreeLockOutcomeTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-85 | Final | CP-27 | callers-85 | `/*/*/(AgentTaskLandMonitoringTests*)\|(AgentTaskLandQueueAgingTests*)\|(AgentTaskLandSweepTests*)\|(C0747LandReceiptReplayTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-86 | Final | tests/Antiphon.Server.LandProtocol.Tests | callers-86 | `/*/*/(AgentTaskLandAdmissionControlledTests*)\|(AgentTaskLandAdmissionTests*)\|(LandReplacementApprovalTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-87 | Final | CP-22 | callers-87 | `/*/*/(AgentTaskLandActiveSourceClaimTests*)\|(AgentTaskLandPublicationTests*)\|(AgentTaskLandRecoveryTests*)\|(RepairSourceDispatchTests*)\|(RepairSourceSettlementTests*)\|(WorkerModeTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-88 | Final | tests/Antiphon.Server.Notifications.Tests | callers-88 | `/*/*/(ScheduleEventTriggerTests*)\|(ScheduleSweepTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-89 | Final | tests/Antiphon.Server.Orchestrator.Tests | callers-89 | `/*/*/(OrchestratorServiceIntegrationTests*)\|(OrchestratorTrackerCadenceTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-90 | Final | tests/Antiphon.Server.OutboundDelivery.Tests | callers-90 | `/*/*/(ChannelOutboundDeadlineTests*)\|(ChannelOutboundDeliveryTests*)\|(ChannelOutboundDispatchIntegrationTests*)\|(ChannelOutboundRecoveryTests*)\|(ChannelOutboundUnifiedPathTests*)\|(ChannelOutboundUnifiedTransportTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-91 | Final | CP-34 | callers-91 | `/*/*/(PhoneHomeTaskCreateTests*)\|(PhoneHomeTaskDispatchProjectionTests*)\|(RemoteCompletionSpillTests*)\|(RemoteExecutableLaunchTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-92 | Final | tests/Antiphon.Server.PostLandMutation.Tests | callers-92 | `/*/*/(MutationAdmissionTests*)\|(MutationDispatchTests*)\|(MutationPipelineTests*)\|(PostLandMutationCustodyTests*)\|(PostLandMutationDeliveryTests*)\|(PostLandMutationWorktreeTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-93 | Final | tests/Antiphon.Server.Quotas.Tests | callers-93 | `/*/*/(ModelAvailabilityCreateTests*)\|(SubscriptionQuotaGateDispatchTests*)/*` | R-2 | All listed classes | 2 | 4 |
| CP-94 | Final | CP-41 | callers-94 | `/*/*/(CardReviewServiceIntegrationTests*)\|(CheckpointSourceApprovalTests*)\|(LandEvidenceWarningDeliveryTests*)\|(ReviewEvidenceConsistencyTests*)\|(ReviewEvidenceDeliveryTests*)\|(ReviewEvidenceResettlementTests*)\|(ReviewEvidenceSettlementTests*)\|(ReviewLoopTests*)\|(VerificationRoundDispatchTests*)/*` | R-2 | All listed classes | 9 | 4 |
| CP-95 | Final | tests/Antiphon.Server.ReviewWeb.Tests | callers-95 | `/*/*/ReviewPackDispatchApiTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-96 | Final | tests/Antiphon.Server.Routing.Tests | callers-96 | `/*/*/(ClaudeEffortByRoleDispatchTests*)\|(CodexDelegateDispatchTests*)\|(ComplexityDispatcherTests*)\|(GrokDelegateDispatchTests*)\|(RoutingPinCandidateDispatchTests*)\|(RoutingPinDispatcherTests*)\|(RoutingExhaustedPlacementTests*)/*` | R-2 | All listed classes | 7 | 4 |
| CP-97 | Final | tests/Antiphon.Server.RunnerCapacity.Tests | callers-97 | `/*/*/(ClaudeCredentialProbeDispatcherTests*)\|(DefaultRunnerPinTests*)\|(DefaultRunnerRerouteTests*)\|(GhostSeatReleaseTests*)\|(GrokCredentialProbeDispatcherTests*)\|(RunnerGrokCredentialProbeDispatcherTests*)\|(TaskPlatformDispatchTests*)\|(TerminalRunnerSeatReservationPolicyTests*)/*` | R-2 | All listed classes | 8 | 4 |
| CP-98 | Final | CP-8 | callers-98 | `/*/*/(C0824RefOnlyLandingTests*)\|(C0824RefOnlyProducerLifecycleTests*)\|(C0824RefOnlyReceiptTests*)\|(PendingSettlementDeliveryTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-99 | Final | CP-35 | callers-99 | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(C2719CallerNoteCollectTests*)\|(C2832HeldMessagePageTests*)\|(C2837ParkedTextTests*)\|(C2850ForgottenAttemptTests*)\|(C2878FoldTests*)\|(C2878PruneTests*)\|(CompletionNoteDurableSweepTests*)/*` | R-2 | All listed classes | 8 | 4 |
| CP-100 | Final | CP-35 | callers-100 | `/*/*/(DeliveryFailurePageTests*)\|(DeliveryWatchdogConditionalFailTests*)\|(LegacyCheckNotePublicationTests*)\|(LinkedUnattemptedQueueWakeTests*)\|(ParkedMessageSweepServiceTests*)\|(PendingNoteWithholdTests*)\|(ReadyGateFailureNoticeDeliveryTests*)\|(SessionMessageQueueCodexPointerTests*)\|(SessionMessageQueueDeliveredSpillRecoveryTests*)/*` | R-2 | All listed classes | 9 | 4 |
| CP-101 | Final | CP-35 | callers-101 | `/*/*/(SessionMessageQueueDeliveryVerificationTests*)\|(SessionMessageQueueServiceTests*)\|(TurnEndGapRestartDeliveryTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-102 | Final | CP-23 | callers-102 | `/*/*/(AgentSessionCancelledTurnTests*)\|(AgentSessionLaunchFailureTests*)\|(AgentSystemPromptLaunchTests*)\|(CodexStartupDeliveryTests*)\|(LaunchHandoffDeadlineTests*)\|(RunnerClaudeFinalLaunchArgvTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-103 | Final | CP-23 | callers-103 | `/*/*/(SessionHealthTests*)\|(SessionRunnerEventPumpTests*)\|(SessionRuntimeActionRecoveryTests*)\|(SessionRuntimeActionRoutingTests*)\|(SessionRuntimeActionTests*)\|(SessionStateCacheReadTests*)\|(SessionStateCommitTests*)\|(SessionStateWarmupTests*)\|(SessionTerminationSourcePersistenceTests*)\|(StaleWorkingTranscriptWatchdogTests*)\|(TranscriptWorkingStateQueryTests*)\|(WorkerModeTests*)/*` | R-2 | All listed classes | 12 | 4 |
| CP-104 | Final | CP-36 | callers-104 | `/*/*/(AgentAttachHerdrTests*)\|(AgentStartRecoveryTests*)\|(AgentTaskStandingAgentDispatchTests*)\|(SpecialistInputTransportTests*)\|(SpecialistPublicationTests*)\|(SpecialistQualificationTests*)\|(StandingSessionQueueSwitchTests*)/*` | R-2 | All listed classes | 7 | 4 |
| CP-105 | Final | tests/Antiphon.Server.Supervision.Tests | callers-105 | `/*/*/(PermissionWaitTests*)\|(StandingBootQueueWitnessTests*)\|(TaskSupervisionVisibilityTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-106 | Final | tests/Antiphon.Server.TaskChecks.Tests | callers-106 | `/*/*/(AgentTaskCheckInterpreterTests*)\|(AgentTaskCheckScheduleTests*)\|(AgentTaskCheckSweepTests*)\|(AgentTaskStallEscalationTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-107 | Final | CP-61 | callers-107 | `/*/*/(AgentTaskCommitEndpointTests*)\|(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)\|(MatrixChildReceiptTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-108 | Final | CP-43 | callers-108 | `/*/*/(BlockedQuestionTests*)\|(BlockedTaskParkReleaseTests*)\|(BlockedTaskParkReplyAdmissionTests*)\|(C1081BlockedCeilingTests*)\|(C1081BlockedProjectionTests*)\|(TaskSupervisionReceiptTests*)/*` | R-2 | All listed classes | 6 | 4 |
| CP-109 | Final | tests/Antiphon.Server.WorktreeCleanup.Tests | callers-109 | `/*/*/(RepositoryMutationLeaseOwnerTests*)\|(WorkerModeTests*)\|(WorktreeLandingCleanupRetryTests*)\|(WorktreeResidueRecoveryTests*)\|(WorktreeRetirementRaceTests*)/*` | R-2 | All listed classes | 5 | 4 |
| CP-110 | Final | CP-15 | callers-110 | `/*/*/C1818GcOwnerRobustnessTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-111 | Final | CP-2 | callers-111 | `/*/*/(AgentTaskAnswerTests*)\|(AgentTaskCatchUpSettlementTests*)\|(AgentTaskDecisionQuestionIntegrationTests*)\|(AgentTaskDispatchFailureTests*)\|(AgentTaskGetPollMetricsTests*)\|(AgentTaskInputFallbackTests*)\|(AgentTaskInternalDecisionLifecycleTests*)/*` | R-2 | All listed classes | 7 | 4 |
| CP-112 | Final | CP-2 | callers-112 | `/*/*/(AgentTaskPoolTests*)\|(AgentTaskRefineTests*)\|(AgentTaskReplyOverlayTests*)/*` | R-2 | All listed classes | 3 | 4 |
| CP-113 | Final | CP-2 | callers-113 | `/*/*/(AreaMapLoaderTests*)\|(C0747LandNoteExpireEndpointTests*)\|(C2800LaunchNoteTests*)\|(CardVerificationPolicyTests*)\|(CardWorkTransitionServiceTests*)/*` | R-2 | All listed classes | 5 | 4 |
| CP-114 | Final | CP-2 | callers-114 | `/*/*/(CheckNoteDeliveryHandoffTests*)\|(ClosingReportNudgeLifecycleTests*)\|(ContinuationSettlementTests*)\|(DelegationQuestionDetectionTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-115 | Final | CP-2 | callers-115 | `/*/*/(DelegationScopeHoldTests*)\|(DelegationScopeLeaseTests*)\|(DiagnosticsBundleServiceUnitTests*)\|(DispatchHoldLedgerTests*)/*` | R-2 | All listed classes | 4 | 4 |
| CP-116 | Final | CP-2 | callers-116 | `/*/*/(PipelineSpeedIntegrationTests*)\|(PoolClaudeEffortTests*)\|(QueueTestClockGuardTests*)\|(RcBridgeProbePlatformTests*)\|(ReviewLayerReviewerCountTests*)\|(ScopeDriftTests*)\|(ScopeResolverAreaTests*)\|(SettlementLockOrderTests*)\|(SiblingToolReportBoundaryTests*)/*` | R-2 | All listed classes | 9 | 4 |
| CP-117 | Final | CP-2 | callers-117 | `/*/*/(TaskProgressStallSweepTests*)\|(TerminalTaskResidueTests*)\|(TestDbFixtureLazyInitializationTests*)\|(TestDbFixtureLifecycleTests*)\|(WatchdogServiceTests*)/*` | R-2 | All listed classes | 5 | 4 |
| CP-118 | Final | CP-5 | callers-118 | `/*/*/CheckoutWarmupTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-119 | Final | CP-65 | callers-119 | `/*/*/(C2607ImpactReleaseTests*)\|(IncrementalSelectionSoundnessTests*)\|(QualificationRestartTests*)\|(RcChunkInputDigestTests*)\|(RcImpactSelectionTests*)\|(RcInputManifestTests*)\|(RcInputOwnersMapTests*)\|(RcProjectSelectionTests*)\|(ReleaseImageProofTests*)\|(ReleaseImpactEnvelopeTests*)/*` | R-2 | All listed classes | 10 | 4 |
| CP-120 | Final | CP-65 | callers-120 | `/*/*/ReleasePublishTests/*` | R-2 | All listed classes | 1 | 4 |
| CP-121 | Final | CP-66 | callers-121 | `/*/*/(DerivedImpactIndexTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-2 | All listed classes | 5 | 4 |
| CP-122 | Final | tests/Antiphon.Server.DispatchBase.Tests | callers-122 | `/*/*/(AgentTaskDispatchBaseGuardTests*)\|(AgentTaskWorktreeBaseCreateTests*)\|(DispatchBaseNotificationTests*)\|(DispatchPreparationTests*)\|(DispatcherSiblingInspectionSchedulingTests*)/*` | R-2 | All listed classes | 5 | 5 |
| CP-123 | Final | tests/Antiphon.Server.DispatchPipeline.Tests | callers-123 | `/*/*/(PreDispatchFailureDeliveryTests*)\|(CompletionWarningDeliveryTests*)\|(DispatchHoldVisibilityTests*)\|(DispatcherLockedQueueTests*)\|(DispatcherSweepLifetimeTests*)\|(PipelineHandoffPilotTests*)\|(RolePolicyToolBundleDispatchTests*)/*` | V-7, R-2 | Obsolete failures and dispatch callers | 7 | 5 |
| CP-124 | Final | tests/Antiphon.Server.TaskCreate.Tests | callers-124 | `/*/*/(AgentTaskCallerResolutionTests*)\|(AgentTaskEventDetailCutTests*)\|(AgentTaskReuseEnqueueTests*)\|(AgentTaskScopeOverlapCreateTests*)\|(AgentTaskServiceIntegrationTests*)\|(DelegationCapabilityTests*)\|(PinnedAgentKindTests*)\|(PinnedProfileLaunchSpecTests*)\|(TaskLaunchTokenBoundaryTests*)/*` | R-2 | All listed classes | 9 | 5 |
| CP-125 | Final | tests/Antiphon.Server.StackContracts.Tests | callers-125 | `/*/*/(DelegateWatchDeliveryTests*)\|(WorktreeDefaultCallerTests*)/*` | R-2 | All listed classes | 2 | 5 |
| CP-126 | Final | tests/Antiphon.Server.Distillation.Tests | callers-126 | `/*/*/(OutputDistillationApplyRaceTests*)\|(OutputDistillationDeliveryTests*)\|(OutputDistillationDispatchTests*)\|(OutputDistillationProducerTests*)/*` | R-2 | All listed classes | 4 | 5 |

## Positive controls

PC-1 omits the session obligation for Blocked. PC-2 omits the cancellation obligation. PC-3 restores the profile requirement on Failed and Succeeded. Each uses the exact V-1 method. The [unbound candidates](../mutations/2026-12-29-card-2865-candidates.md) await SourceLanding Mutation.
