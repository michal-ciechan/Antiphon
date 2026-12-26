# CARD-0682 final repair after Review round 3

## Scope

Original Code task and landing owner c60d77e8-f489-47c4-8501-0c5571474798. Repair f90dd717-9a1e-47f6-b812-69b58fbf18a2, feat/card-task-f90dd717 in /work/worktrees/ws-25-d10. Assignment .antiphon/inbox/24265d3a-afa8-41d4-a1be-5e6d89fd26c8.md and Review e05664e0. Task base 4cff72619bf06cf441c5484a70af92f9648a907a. Original card base dc423d00d0962e40e69269eb3f57e45267ecafd9. Previous outcomes, including the original six observer comparisons, are in .antiphon/task-c60d77e8.md, .antiphon/task-1a1b6e28.md and .antiphon/task-a9310eeb.md. The third Review was Interim. No fourth round.

The brief supplies the acceptance cases. There is no separate landed CARD-0682 plan, numbered V-n or R-n, required live acceptance, bound mutation pack or named PC-n/variant. Zero named controls. All positive controls remain pending for caller-commissioned method-scoped SourceLanding Mutation. No mutant red, restore or green claimed. No approval, land, restart or deployment. Activation impact is server only.

## Blocker review

- B2 protects the active turn and a private draft. The queue reuses Claude's bottom-box and collapsed line-count check for Enter-only recovery and the receipt loop. Plain corrections require the whole normalized body. The runtime compares the expected composer, including the paste number, to the screen paired with the conditional write, even after a stale observation. This uses the screen that the runtime already obtains. A detached queue-only check would permit the next observation to submit a substituted draft. Codex and Grok corrections get no repeated Enter through this loop. Working Grok remains held at admission. Ordinary messages keep their previous retry schedule, fragment evidence and overflow handling.
- B3 protects one body write and one actual submission. Once the Enter-only manual promotion writes Enter, the same row becomes Sent without a verdict before the receipt wait. The original generation and transcript floor survive. A missing receipt bypasses the delivery-failure requeue and returns the same 409 warning as the initial Claude attempt. Another send-now encounters the existing Pending-only admission rule. A refused write never reaches the status change. The existing transcript observer can still confirm a complete late prompt.
- Integrity and availability trade-off. A hidden, cut-off or changed draft suppresses further correction Enters. A missing receipt can leave one correction waiting for transcript evidence or existing reconciliation. There is no extra timer, seat, queue, kill path, durable field or automatic resend. A collapsed placeholder cannot authenticate hidden bytes. On recovery a previously substituted paste with indistinguishable display and line count cannot be distinguished. During a retry even a changed paste number fails the comparison. No credentials, permissions, files, migrations or restart paths change. Outside writes to owned worktree and evidence paths are unsupported.
- The repair changes portable queue/runtime code. It adds no OS-selected behavior or optional configuration. The test harness runs the HTTP endpoints, real queue and conditional input path with an in-process adapter. No running user session was exercised. Both runner catalogue GETs succeeded. The Windows obligations below remain open.

## Verification

- Test-only 00a72f69f367df8f26a4e960e5d7890767e8256c, run 20261226-131444-9679. Six failures in seven new cases. Empty Claude and Codex, private draft and stale draft each wrote three Enters instead of one. The collapsed paste wrote three instead of two. Send-now twice wrote two bodies instead of one. The unreadable control already passed. One manifest parse attempt with an unescaped filter pipe ran no row.
- Production c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8, run 20261226-132603-3764. 1,749 passed, one failed and zero skipped across 24 rows. The first local manifest generator missed reused producers, so a missing-manifest invocation was refused before any row. All 499 prior direct cases passed and all seven new Enter/body assertions passed. I had applied Claude's null-verdict expectation to Codex as well. The separate Codex failure handler records NoTranscriptRecord and reverts to Pending. The new assertion was wrong about that existing behavior. The error belongs to this repair's test. The original three rounds' tests are unchanged.
- Test-only d85727c1b682fc2d91a18f2411fc74eea3d891c6. The new test now asserts both exact persisted fields per provider, retaining all Enter, submission, draft and kill assertions. No timeout changes or retry of an unchanged proof. Only the red CP-1 row is selected again. Run 20261226-140452-65b1 passed all 34 with zero skips. Combining its CP-1 with the 23 passing rows at the production SHA gives 1,750 distinct passing Linux cases. This is a split proof. The two index runs gave identical generated content. No runtime changes after c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8.
- All checkpoints used scripts/antiphon checkpoints run, the respective committed HEAD as --expected-source-sha, head mode and native build outputs. The manifest paths were .antiphon/f90d/red.md and .antiphon/f90d/final.md with --rows CP-1 for the repair run. The checkpoint tool takes build and row slots. The two explicit non-checkpoint drivers ran scripts/antiphon build-slot with --label card0682-b2-b3-index and --label card0682-provider-test-index respectively, each followed by -- scripts/antiphon regenerate-derived-impact-index. Production slot=granted waited=46s held=48s. Final test edit slot=granted waited=14s held=42s. Both returned unchanged. The wrapper warned that the non-dotnet driver does not automatically inherit the CPU cap. No whole assembly, Unit lane, migration row or other direct test driver.
- CP-1 to CP-6 total 506 direct cases. CP-7 covers the runtime changed at the conditional write. CP-8 to CP-12 cover the remaining portable explicit globs, policy checks and impact index. The matched kinds are codex-real-cli-boot, input-delivery-uncertainty, e2e-unknown-input-hold, layering-guard and test-fixture-cleanup. The E2E row is Windows-only. The derived-reader expansion separately caps 143 readers for AgentSessionRuntime and 130 for SessionMessageQueueService, with overlap. The uncapped expansion belongs to release qualification.
- CP-13 to CP-24 are all 12 parallel repository invariant filters resolved by impacted-classes --repository-invariants --json at the production SHA. 808 passed. The six policy classes in CP-9 and CP-24 total 58. With 11 MechanicalPcContractTests, five TaskPlatformGuidanceTests and 13 C1729LayeringGuardTests the union is 87. CP-23 includes TestFixtureCleanupGuardTests. Each TRX result was joined to its test definition and checked against its filter, each class and method operand had nonzero results and the invariant namespaces matched. Run, build and row receipts had clean, verified source at both ends. A transient owner lookup timeout in the Final log did not interrupt the executor.
- R1 needs an Orchestrator to commission Debug for 20261226-132603-3764, exact SHA and filters below. Debian GNU/Linux 12, 24 cores. Load 34.19 / 25.58 / 23.05 at 13:26:00 UTC and 37.65 / 31.41 / 25.31 at 14:03:02 UTC. Wall 2,223.745s, execution 1,935.236s and admission-only 288.509s. Sum of per-build waits 1,105s and per-row waits 1,293s overlap. One build at a time, up to two test rows. No individual row over 30 minutes. Inspect slot contention, fixture startup and the longest row CP-1. No low-load wait or subdelegation.

## Outstanding Windows checks before landing

Use a Windows runner and the eventual candidate SHA. The native scope remains incomplete. These are the classes and filters checked against the selector and source declarations.

- tests/Antiphon.Tests for this repair — AgentSessionServiceIntegrationTests, SessionMessageQueueGrokPtyIntegrationTests, SessionMessageQueuePtyIntegrationTests, SessionQueueReceiptPlumbingTests.
- tests/Antiphon.E2E — AgentTaskLandDeliveryE2ETests.C488_ReviewDeliveryCrashMatrix_Batch4* with idle-lost-wakeup and before-typing.
- tests/Antiphon.Tests from previous rounds — GrokDelegateEndToEndTests, Card1277PtyHostFixtureTests, DelegationReportFormatterTests.reported_repository_paths_normalize_relative_and_absolute_windows_forms.
- tests/Antiphon.Agents.Codex.Tests — explicit headed CodexBootWedgeProbeTests and all real cases of CodexComposerContractTests and CodexContractTests with ANTIPHON_REAL_CLI_STUB_TESTS=1 and the installed CLI. The original CP-6 skipped 12 across both classes. The nine in the subsequent CP-17 overlap. There are three real arguments in CodexContractTests and nine in CodexComposerContractTests, 12 distinct cases in total.

## R11

1. Zero new shell, Git, CLI or PTY children per case including cleanup. No per-process Windows surcharge or separate design budget. Shared test infrastructure and the independent boot canary are outside these seven cases.
2. PhoneHomeOutageHarness clones isolated schemas using shared PostgreSQL infrastructure. It still constructs a per-case web host with its own adapter, database and session-bound queue. The first empty Claude case took 44.88s in Final, including startup. The other six took 8.80 to 13.05s each. Isolating host setup from the session graph would require a fixture change beyond this repair.
3. WorkingAsync seeds the task directly. In-process HTTP creates the real marked row. Three conditional refusals reproduce the genuine typed Pending row before the two promotions.
4. One body and one session per variant. The two manual presses show the actual duplicate write. Empty, pasted, foreign, stale and unreadable composer cases discriminate the retry decision.
5. No test sleeps. The harness uses its existing compressed one-second retry interval and three-second receipt deadline. The advancing clock adds eight seconds after the synchronous attempt and 51 before the next manual promotion. This models a delayed receipt, without running a live tool or waiting for production timeouts.
6. Assertions check actual input shape, submission count, draft text, HTTP conflict, warning, persisted status and verdict, and whether the agent was killed.
7. Runtime admission uses the same screen that gives the conditional write its observation. It compares the previously seen draft or paste to that screen. A stale refusal creates a new observation. No extra snapshot, hash or Git lookup on the write path.
8. The composer and body are bounded strings. The line-count comparison scans a single body. There is no per-row scan of a collection or tree.
9. The existing MessageQueue test group serializes cases. Production uses the session lock. Independent rows can overlap within checkpoint scheduler limits.
10. These in-process cases introduce no process limiter or new children. Existing limits and the exclusive PTY project scheduling remain.
11. Each project shares its verified build per source group. The initial test-only run and the corrected row each build just the PhoneHome project. Final used 16 project producers.
12. Counts and filter membership are from fresh TRX, including all seven parameters/cases and all 27 original C0682 cases. Per-case timing, class counts and unedited checkpoint trailers follow. No runtime performance is inferred from skipped Windows cases.

## Final manifest

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Server.PhoneHome.Tests -> bin-c682-1/` | B2-B3 | `/*/*/(C0682CorrectionTests*)/*` | B2-B3 | pass | 34 | 7 |
| CP-2 | S2 | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c682-2/` | recovery | `/*/*/(SessionMessageQueueCodexPointerTests*)\|(SessionMessageQueueInterruptedAttemptTests*)\|(SessionMessageQueueUnreadableDialogTests*)\|(SessionMessageQueueServiceTests*)/*` | recovery | pass | 87 | 4 |
| CP-3 | S2 | `tests/Antiphon.Server.PhoneHome.Tests -> bin-c682-1/` | phone-home | `/*/*/(PhoneHomeImmediateSendTests*)\|(PhoneHomeOutageMentionTests*)\|(PhoneHomeQueuedTurnTests*)\|(PhoneHomeStrandedQueueTests*)/*` | phone-home | pass | 55 | 4 |
| CP-4 | S2 | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c682-2/` | swallowed-enter | `/*/*/(C2742SwallowedEnterTests*)\|(C2742RefundedTypingTests*)\|(C2742UnconfirmedTypingAlarmTests*)\|(C2742OverflowRecoveryTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionMessageQueueWedgedHeadTests*)/*` | swallowed-enter | pass | 86 | 4 |
| CP-5 | S2 | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c682-2/` | verification | `/*/*/(SessionMessageQueueDeliveryVerificationTests*)/*` | verification | pass | 127 | 5 |
| CP-6 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | refine | `/*/*/(AgentTaskCheckSweepTests*)\|(AgentTaskRefineTests*)\|(AgentTaskMidTurnRefineTests*)\|(AgentTaskInputSpillTests*)\|(AgentTaskInputFallbackTests*)\|(ClaudeDialogDeliveryTests*)/*` | refine | pass | 117 | 5 |
| CP-7 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | runtime | `/*/*/(AgentSessionRuntimeTests*)\|(AgentSessionRuntimeBoundedReadTests*)/*` | runtime | pass | 81 | 3 |
| CP-8 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | uncertainty | `/*/*/(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(CodexCliObservationGapTests*)/*` | uncertainty | pass | 81 | 4 |
| CP-9 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | guards | `/*/*/(DerivedImpactIndexTests*)\|(TestClassificationPolicyTests*)\|(SlowTestTripwireTests*)\|(SlowTestRegistryMergeTests*)/*` | guards | pass | 78 | 4 |
| CP-10 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | boot | `/*/*/(CodexBootPointerCanaryTests*)/*` | boot | pass | 1 | 2 |
| CP-11 | S2 | `tests/Antiphon.Server.Hosting.Tests -> bin-c682-4/` | abandon | `/*/*/(SessionQueueAbandonTests*)/*` | abandon | pass | 22 | 2 |
| CP-12 | S2 | `tests/Antiphon.Server.Attention.Tests -> bin-c682-5/` | attention | `/*/*/(AttentionServiceTests*)/*` | attention | pass | 173 | 3 |
| CP-13 | S2 | `tests/Antiphon.Agents.Pty.Tests -> bin-c682-6/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 16 | 2 |
| CP-14 | S2 | `tests/Antiphon.E2E -> bin-c682-7/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 2 | 2 |
| CP-15 | S2 | `tests/Antiphon.GitInProcess.Tests -> bin-c682-8/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 3 | 2 |
| CP-16 | S2 | `tests/Antiphon.MarkdownPdf.Tests -> bin-c682-9/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 1 | 2 |
| CP-17 | S2 | `tests/Antiphon.Messaging.Tests -> bin-c682-10/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 3 | 2 |
| CP-18 | S2 | `tests/Antiphon.PtyHost.Tests -> bin-c682-11/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 4 | 2 |
| CP-19 | S2 | `tests/Antiphon.Resilience.Tests -> bin-c682-12/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 2 | 2 |
| CP-20 | S2 | `tests/Antiphon.Server.Git.Tests -> bin-c682-13/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 3 | 2 |
| CP-21 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c682-14/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 92 | 2 |
| CP-22 | S2 | `tests/Antiphon.Tests.AssemblyCensus -> bin-c682-15/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 16 | 4 |
| CP-23 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c682-16/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 304 | 4 |
| CP-24 | S2 | `tests/Antiphon.Tests -> bin-c682-3/` | invariants | `/*/*.Invariants/*/*` | invariants | pass | 362 | 4 |

## Source and results

### 20261226-131444-9679

Tested 00a72f69f367df8f26a4e960e5d7890767e8256c on feat/card-task-f90dd717 in /work/worktrees/ws-25-d10. Head mode, clean tracked source and verified builds at both boundaries. 1 passed, 6 failed, 0 skipped.

| Producer | Project | Build s | Slot | Wait s |
|---|---|---:|---|---:|
| bin-b1 | tests/Antiphon.Server.PhoneHome.Tests | 100.58 | granted | 81 |

| Row | Outcome | Executed | Class counts from TRX |
|---|---|---:|---|
| CP-1 | red | 7 | C0682CorrectionTests 7 |


```text
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, empty) 00:00:42.6779602
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(Codex, empty) 00:00:12.3707123
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, draft) 00:00:08.2263761
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, unreadable) 00:00:06.9578613
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, paste) 00:00:09.1146154
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, stale) 00:00:09.0260931
CP-1 Failed Send_now_twice_after_refused_enter_never_retypes_an_unconfirmed_correction 00:00:17.2712217
CHECKPOINT CP-1 commit=00a72f69f367df8f26a4e960e5d7890767e8256c build=ok filter=/*/*/C0682CorrectionTests/(Correction_repeats_enter_only_for_our_remaining_paste*)|(Send_now_twice_after_refused_enter_never_retypes_an_unconfirmed_correction*) executed=7 passed=1 failed=6 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-131444-9679/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=00a72f69f367df8f26a4e960e5d7890767e8256c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=115.875s wall=115.884s
PHASES CP-1 slotWait=81s build=100.580713s startup=3.2747299s testsWall=105.7147702s teardown=2.4727514s hostWall=111.4622511s
BUDGET wall=304.008s execution=222.961s admissionOnly=81.047s
```

### 20261226-132603-3764

Tested c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 on feat/card-task-f90dd717 in /work/worktrees/ws-25-d10. Head mode, clean tracked source and verified builds at both boundaries. 1749 passed, 1 failed, 0 skipped.

| Producer | Project | Build s | Slot | Wait s |
|---|---|---:|---|---:|
| bin-c682-1 | tests/Antiphon.Server.PhoneHome.Tests | 55.03 | granted | 15 |
| bin-c682-2 | tests/Antiphon.Server.SessionQueue.Tests | 20.40 | granted | 93 |
| bin-c682-3 | tests/Antiphon.Tests | 154.73 | granted | 154 |
| bin-c682-4 | tests/Antiphon.Server.Hosting.Tests | 99.32 | granted | 153 |
| bin-c682-5 | tests/Antiphon.Server.Attention.Tests | 21.21 | granted | 110 |
| bin-c682-6 | tests/Antiphon.Agents.Pty.Tests | 23.06 | granted | 34 |
| bin-c682-7 | tests/Antiphon.E2E | 25.16 | granted | 72 |
| bin-c682-8 | tests/Antiphon.GitInProcess.Tests | 23.28 | granted | 21 |
| bin-c682-9 | tests/Antiphon.MarkdownPdf.Tests | 15.91 | granted | 52 |
| bin-c682-10 | tests/Antiphon.Messaging.Tests | 16.12 | granted | 27 |
| bin-c682-11 | tests/Antiphon.PtyHost.Tests | 23.65 | granted | 82 |
| bin-c682-12 | tests/Antiphon.Resilience.Tests | 14.12 | granted | 33 |
| bin-c682-13 | tests/Antiphon.Server.Git.Tests | 20.46 | granted | 85 |
| bin-c682-14 | tests/Antiphon.SessionRunner.Tests | 26.93 | granted | 38 |
| bin-c682-15 | tests/Antiphon.Tests.AssemblyCensus | 43.12 | granted | 76 |
| bin-c682-16 | tests/Antiphon.Tests.Invariants | 11.60 | granted | 60 |

| Row | Outcome | Executed | Class counts from TRX |
|---|---|---:|---|
| CP-3 | green | 55 | PhoneHomeImmediateSendTests 13, PhoneHomeOutageMentionTests 8, PhoneHomeQueuedTurnTests 18, PhoneHomeStrandedQueueTests 16 |
| CP-1 | red | 34 | C0682CorrectionTests 34 |
| CP-2 | green | 87 | SessionMessageQueueCodexPointerTests 29, SessionMessageQueueInterruptedAttemptTests 25, SessionMessageQueueServiceTests 26, SessionMessageQueueUnreadableDialogTests 7 |
| CP-4 | green | 86 | C2742OverflowRecoveryTests 6, C2742RefundedTypingTests 4, C2742SwallowedEnterTests 4, C2742UnconfirmedTypingAlarmTests 5, SessionMessageQueuePhoneHomeDropTests 5, SessionMessageQueueWedgedHeadTests 62 |
| CP-5 | green | 127 | SessionMessageQueueDeliveryVerificationTests 127 |
| CP-7 | green | 81 | AgentSessionRuntimeBoundedReadTests 18, AgentSessionRuntimeTests 63 |
| CP-6 | green | 117 | AgentTaskCheckSweepTests 39, AgentTaskInputFallbackTests 13, AgentTaskInputSpillTests 15, AgentTaskMidTurnRefineTests 39, AgentTaskRefineTests 9, ClaudeDialogDeliveryTests 2 |
| CP-8 | green | 81 | CodexCliObservationGapTests 10, GrokRulesCompactionRecoveryTests 11, GrokRulesReadyOrderingTests 5, LandRefusalDeliveryWitnessTests 24, StandingSessionSwitchConcurrencyTests 31 |
| CP-9 | green | 78 | DerivedImpactIndexTests 26, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2, TestClassificationPolicyTests 45 |
| CP-10 | green | 1 | CodexBootPointerCanaryTests 1 |
| CP-11 | green | 22 | SessionQueueAbandonTests 22 |
| CP-12 | green | 173 | AttentionServiceTests 173 |
| CP-13 | green | 16 | ConPtyEnvironmentIsolationGuardTests 6, LiveClaudeEvidenceWiringInvariantTests 3, LiveClaudeExecutableWiringInvariantTests 1, LiveClaudeInventoryTests 1, NativeLinuxPolicyWitnessTests 3, ProcessSpawnLimitInvariantTests 1, TestClassificationGuardTests 1 |
| CP-14 | green | 2 | AntiphonAppFixtureHostPathInvariantTests 1, TestClassificationGuardTests 1 |
| CP-15 | green | 3 | GitInProcessAssemblyTests 3 |
| CP-16 | green | 1 | FakeBrowserSolutionInvariantTests 1 |
| CP-17 | green | 3 | PublishWorkflowSanityTests 2, TestClassificationGuardTests 1 |
| CP-18 | green | 4 | NativeLinuxPolicyWitnessTests 3, TestClassificationGuardTests 1 |
| CP-19 | green | 2 | ResilienceAssemblyTests 2 |
| CP-20 | green | 3 | ServerGitAssemblyTests 3 |
| CP-21 | green | 92 | C0824WorkspaceSlotTimeoutBudgetTests 82, NativeLinuxPolicyWitnessTests 3, PtyHostDeploymentGuardTests 3, TestClassificationGuardTests 1, WindowsShellGuardAuditTests 3 |
| CP-22 | green | 16 | CensusAssembliesTests 3, CheckpointAssemblyGuardTests 5, CheckpointLaneCensusTests 3, HistoricalCheckpointCaseSelectionTests 1, LiveClaudeCoreRosterTests 1, RepositoryInvariantRosterTests 3 |
| CP-23 | green | 304 | AdditiveMigrationRuleWitnessTests 8, AgentContextContractTests 10, AntiphonTestsProjectReferenceGuardTests 7, AppHostBrokerSourceGuardTests 2, BlockedTaskParkProjectionTests 2, BootstrapCheckInvariantTests 1, BuildSlotClientClockGuardTests 12, Card1451PlanFoldTests 4, CardFilePrivacyDocumentationTests 1, CardFileRepositoryTryKillTests 1, CheckpointRepeatDocumentationTests 1, CheckpointTaskScriptInvariantTests 1, CheckpointToolProjectContractTests 11, CodexBoundaryGuardTests 5, CodexRunnerBoundaryGuardTests 5, CommitOnSettleDocumentationTests 2, CustodyHelperContractTests 11, DelegationAllowedRootsFileTests 1, DelegationHarnessCensusTests 7, DirectoryBuildRspTests 2, DispatchBaseWarningRosterTests 11, DistillerCommandInvariantTests 1, DockerDeliveryObservationInvariantTests 1, DockerStackDocumentationTests 22, DotnetToolManifestContractTests 2, E2EArtifactPathGuardTests 6, E2ECopyOwnedPtyHostAppHostContractTests 1, EvidencePolicyWorkflowTests 4, ExpectedPlatformSkipClosureTests 1, Grok47RoutingNameCensusTests 1, HerdrBoundaryGuardTests 4, HerdrRunnerBoundaryGuardTests 5, HostedPumpCancellationGuardTests 10, KeepSixCommandInvariantTests 1, KeepSixDocumentationTests 3, LandGraphAuditProjectInstanceTests 1, LinkedTestHelperClosureTests 3, LinuxOnlyExpectedSkipClosureTests 1, MergeArtifactGuardTests 2, MidTurnInterruptDocumentationTests 1, OrchestratorInstructionsGuidanceTests 6, OsWitnessCheckInvariantTests 1, PackageVersionPinContractTests 2, PerTaskFinalUnitLaneWitnessTests 1, PipelineDefinitionDocumentationTests 1, PipelineHandoffRouteDocumentationTests 4, PlanCoverageBindingInvariantTests 3, PostgresConnectionPolicyGuardTests 6, PostgresPoolConfigurationTests 1, PostgresSnapshotJobInvariantTests 1, ProcessSpawnTimeoutPolicyTests 2, ProviderEndpointProjectionInvariantTests 2, PtyHostReaperInvariantTests 1, PublishedRoutingDocumentationTests 9, RcProjectCategoryCatalogTests 1, ReleaseBranchModelDocumentationTests 5, RepairSourceDocumentationTests 3, RepositoryChildRecoveryCommandInvariantTests 1, RepositoryMutationLeaseInvariantTests 1, ReviewTestQualityChecklistWitnessTests 4, RunnerDrainScriptInvariantTests 1, RunnerPushCredentialDocsTests 1, RunnerReadSourcePinTests 1, RunnerSlotsCommandInvariantTests 1, SeedSmokeTargetingPackContractTests 4, SelectorLineEndingAttributeTests 1, Server2PostgresDeployInvariantTests 1, ServerRepositoryMirrorsInvariantTests 1, SessionRunnerGrokLineEndingContractTests 1, ShellFixtureLineEndingContractTests 2, StableBuildOutputDocumentationTests 39, StandingPipelinePolicyDocumentationTests 12, TestDataPruneCommandInvariantTests 1, TestFixtureCleanupGuardTests 1, TestProjectSolutionMembershipTests 3, TrackedPathCaseCollisionInvariantTests 2, WatchedTestRunInvariantTests 1, WhyMissedWriteUpContractTests 1 |
| CP-24 | green | 362 | AreaMapContractTests 6, AwayDigestSendInvariantTests 1, BootStallDocumentationTests 5, BuildOutputNestingTests 18, C0824TransportLimiterTests 10, C1514LandingSplitBudgetTests 5, C1729LayeringGuardTests 13, ChannelOutboundContractTests 2, CheckpointManifestDocumentationTests 10, CodexRootExecContractInvariantTests 2, D2AdvisoryDocumentationTests 7, DerivedImpactIndexInvariantTests 3, EfLambdaClockGuardTests 12, ExpectationWatchdogJobInvariantTests 1, ExpectedDurationSyncTests 7, ExpectedPlatformSkipRosterInvariantTests 10, GitRepositoryProbeBoundaryTests 6, GrokRunnerImageContractTests 26, IncrementalSelectionSoundnessInvariantTests 2, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, LandDeliveryWaitRoutingTests 4, LandNonCodeSkipInvariantTests 1, LiveLaneExecutableInvariantTests 4, LiveLaneFingerprintInvariantTests 1, LiveLaneGateScanInvariantTests 2, LiveLaneInventoryInvariantTests 3, LiveLaneIsolationInvariantTests 2, MechanicalPcContractTests 11, NativeLinuxPolicyWitnessMutationTests 12, NativeLinuxPolicyWitnessTests 3, NativeWindowsFixtureGateTests 5, OrchestratorBundleOwnershipTests 11, PhoneHomeCompletedCardTransportInvariantTests 1, PlanCheckpointClassSelectionGuardTests 4, PostgresSnapshotInvariantTests 2, PostLandMutationContractTests 30, PostLandRetrospectiveContractTests 4, ProviderEndpointDocumentationTests 3, RcCoverageAdmissionTests 1, RcRosterRepairTests 3, RegisterPostgresSnapshotInvariantTests 1, RetiredTempContainerHostInvariantTests 1, RollingProductionMountInvariantTests 2, RunnerBranchContractDocumentationTests 11, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, ScriptModelSpawnLaneTests 36, SequentialOverrideWordingTests 4, Server2PostgresComposeInvariantTests 11, SessionRunnerAbsenceEvidenceDocumentationTests 1, SiblingInspectionDeadlineWitnessTests 1, StandingBootDocumentationTests 3, TaskPlatformGuidanceTests 5, TestClassificationGuardTests 1, TestDbFixtureLazyInitializationInvariantTests 1, TestLaneCategoryGuardTests 2, VolumeRetirementPublicationInvariantTests 1, WindowsUnitPlatformAdmissionInvariantTests 5 |


```text
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, empty) 00:00:44.8807798
CP-1 Passed Send_now_twice_after_refused_enter_never_retypes_an_unconfirmed_correction 00:00:11.6698907
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, stale) 00:00:13.0507797
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, paste) 00:00:09.0601400
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, unreadable) 00:00:08.7987903
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, draft) 00:00:09.4070688
CP-1 Failed Correction_repeats_enter_only_for_our_remaining_paste(Codex, empty) 00:00:12.8534197
CHECKPOINT CP-3 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(PhoneHomeImmediateSendTests*)|(PhoneHomeOutageMentionTests*)|(PhoneHomeQueuedTurnTests*)|(PhoneHomeStrandedQueueTests*)/* executed=55 passed=55 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-3/run.trx slot=granted waited=100s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=100s executed=201.717s wall=301.812s
PHASES CP-3 slotWait=115s build=55.0332601s startup=14.8218382s testsWall=175.1325828s teardown=6.8877386s hostWall=196.8421597s
CHECKPOINT CP-1 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*/(C0682CorrectionTests*)/* executed=34 passed=33 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=375.710s wall=375.728s
PHASES CP-1 slotWait=0s build=0s startup=2.8397638s testsWall=362.5457721s teardown=5.6068681s hostWall=370.9924042s
CHECKPOINT CP-2 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*/(SessionMessageQueueCodexPointerTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueueUnreadableDialogTests*)|(SessionMessageQueueServiceTests*)/* executed=87 passed=87 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-2/run.trx slot=granted waited=73s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=73s executed=202.707s wall=275.826s
PHASES CP-2 slotWait=166s build=20.3960964s startup=11.5737154s testsWall=85.8019322s teardown=3.5862161s hostWall=100.9618634s
CHECKPOINT CP-4 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(C2742SwallowedEnterTests*)|(C2742RefundedTypingTests*)|(C2742UnconfirmedTypingAlarmTests*)|(C2742OverflowRecoveryTests*)|(SessionMessageQueuePhoneHomeDropTests*)|(SessionMessageQueueWedgedHeadTests*)/* executed=86 passed=86 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-4/run.trx slot=granted waited=143s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=143s executed=268.509s wall=411.607s
PHASES CP-4 slotWait=143s build=0s startup=18.39698s testsWall=107.5789738s teardown=3.9988543s hostWall=129.9748082s
CHECKPOINT CP-5 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(SessionMessageQueueDeliveryVerificationTests*)/* executed=127 passed=127 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-5/run.trx slot=granted waited=120s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=120s executed=147.608s wall=267.668s
PHASES CP-5 slotWait=120s build=0s startup=14.0910124s testsWall=122.474039s teardown=7.5527132s hostWall=144.1177646s
CHECKPOINT CP-7 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(AgentSessionRuntimeTests*)|(AgentSessionRuntimeBoundedReadTests*)/* executed=81 passed=81 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-7/run.trx slot=granted waited=25s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=25s executed=77.310s wall=102.324s
PHASES CP-7 slotWait=179s build=154.7265534s startup=18.5085802s testsWall=30.0536604s teardown=22.1371844s hostWall=70.6994252s
CHECKPOINT CP-6 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*/(AgentTaskCheckSweepTests*)|(AgentTaskRefineTests*)|(AgentTaskMidTurnRefineTests*)|(AgentTaskInputSpillTests*)|(AgentTaskInputFallbackTests*)|(ClaudeDialogDeliveryTests*)/* executed=117 passed=117 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-6/run.trx slot=granted waited=46s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=46s executed=149.491s wall=195.512s
PHASES CP-6 slotWait=46s build=0s startup=19.5365375s testsWall=122.6650251s teardown=3.1845585s hostWall=145.3861212s
CHECKPOINT CP-8 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(CodexCliObservationGapTests*)/* executed=81 passed=81 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-8/run.trx slot=granted waited=22s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=22s executed=142.764s wall=164.813s
PHASES CP-8 slotWait=22s build=0s startup=18.9773532s testsWall=115.888159s teardown=4.2839328s hostWall=139.1494448s
CHECKPOINT CP-9 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(DerivedImpactIndexTests*)|(TestClassificationPolicyTests*)|(SlowTestTripwireTests*)|(SlowTestRegistryMergeTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-9/run.trx slot=granted waited=5s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=5s executed=220.755s wall=225.762s
PHASES CP-9 slotWait=5s build=0s startup=15.996092s testsWall=199.391769s teardown=0.2999257s hostWall=215.6877866s
CHECKPOINT CP-10 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*/(CodexBootPointerCanaryTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-10/run.trx slot=granted waited=93s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-10 waited=93s executed=49.493s wall=142.565s
PHASES CP-10 slotWait=93s build=0s startup=22.7093752s testsWall=15.2459506s teardown=6.5896614s hostWall=44.5449872s
CHECKPOINT CP-11 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-11/run.trx slot=granted waited=52s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-11 waited=52s executed=75.223s wall=127.252s
PHASES CP-11 slotWait=205s build=99.3206519s startup=2.6315349s testsWall=58.9151443s teardown=10.4758016s hostWall=72.0224806s
CHECKPOINT CP-12 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-12/run.trx slot=granted waited=30s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-12 waited=30s executed=84.926s wall=114.968s
PHASES CP-12 slotWait=140s build=21.2106748s startup=21.2677639s testsWall=51.1625965s teardown=7.3056522s hostWall=79.7360127s
CHECKPOINT CP-13 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-13/run.trx slot=granted waited=31s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-13 waited=31s executed=23.121s wall=54.177s
PHASES CP-13 slotWait=65s build=23.0588094s startup=3.0507262s testsWall=15.835136s teardown=0.504551s hostWall=19.3904132s
CHECKPOINT CP-14 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-14/run.trx slot=granted waited=50s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-14 waited=50s executed=9.271s wall=59.335s
PHASES CP-14 slotWait=122s build=25.1638509s startup=2.5074388s testsWall=0.3067343s teardown=0.648936s hostWall=3.463109s
CHECKPOINT CP-15 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-15/run.trx slot=granted waited=55s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-15 waited=55s executed=31.356s wall=86.411s
PHASES CP-15 slotWait=76s build=23.2817349s startup=2.6836673s testsWall=21.7568173s teardown=0.7496935s hostWall=25.1901782s
CHECKPOINT CP-16 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-16/run.trx slot=granted waited=75s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-16 waited=75s executed=7.699s wall=82.806s
PHASES CP-16 slotWait=127s build=15.9099043s startup=2.6600694s testsWall=0.0398329s teardown=0.509728s hostWall=3.2096305s
CHECKPOINT CP-17 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-17/run.trx slot=granted waited=133s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-17 waited=133s executed=7.882s wall=140.970s
PHASES CP-17 slotWait=160s build=16.1166975s startup=2.7955856s testsWall=0.116924s teardown=0.4985883s hostWall=3.411098s
CHECKPOINT CP-18 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-18/run.trx slot=granted waited=31s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-18 waited=31s executed=10.300s wall=41.337s
PHASES CP-18 slotWait=113s build=23.6501409s startup=2.6799452s testsWall=0.3388598s teardown=0.4350894s hostWall=3.4538945s
CHECKPOINT CP-19 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-19/run.trx slot=granted waited=35s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-19 waited=35s executed=22.276s wall=57.292s
PHASES CP-19 slotWait=68s build=14.1220254s startup=2.4446547s testsWall=15.4431379s teardown=0.4013542s hostWall=18.2891469s
CHECKPOINT CP-20 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-20/run.trx slot=granted waited=48s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-20 waited=48s executed=10.943s wall=58.971s
PHASES CP-20 slotWait=133s build=20.4638874s startup=2.5639858s testsWall=3.4032164s teardown=0.2403893s hostWall=6.2075915s
CHECKPOINT CP-21 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=92 passed=92 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-21/run.trx slot=granted waited=19s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-21 waited=19s executed=11.264s wall=30.293s
PHASES CP-21 slotWait=57s build=26.9256484s startup=4.1744995s testsWall=1.6478912s teardown=0.853287s hostWall=6.6756775s
CHECKPOINT CP-22 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-22/run.trx slot=granted waited=29s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-22 waited=29s executed=46.162s wall=75.188s
PHASES CP-22 slotWait=105s build=43.118395s startup=2.5198285s testsWall=37.485356s teardown=0.648212s hostWall=40.6533967s
CHECKPOINT CP-23 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=ok filter=/*/*.Invariants/*/* executed=304 passed=304 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-23/run.trx slot=granted waited=58s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-23 waited=58s executed=144.542s wall=202.567s
PHASES CP-23 slotWait=118s build=11.6040915s startup=2.7600878s testsWall=136.2276587s teardown=0.8025091s hostWall=139.7902556s
CHECKPOINT CP-24 commit=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 build=reused filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-132603-3764/rows/CP-24/run.trx slot=granted waited=20s dirty=0 source=c2c8392846f2c2119caea86e4f6b8d2e1e9fcfd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-24 waited=20s executed=243.770s wall=263.783s
PHASES CP-24 slotWait=20s build=0s startup=18.5922465s testsWall=218.3274891s teardown=0.9667576s hostWall=237.8864934s
BUDGET wall=2223.745s execution=1935.236s admissionOnly=288.509s
```

### 20261226-140452-65b1

Tested d85727c1b682fc2d91a18f2411fc74eea3d891c6 on feat/card-task-f90dd717 in /work/worktrees/ws-25-d10. Head mode, clean tracked source and verified builds at both boundaries. 34 passed, 0 failed, 0 skipped.

| Producer | Project | Build s | Slot | Wait s |
|---|---|---:|---|---:|
| bin-c682-1 | tests/Antiphon.Server.PhoneHome.Tests | 37.59 | granted | 37 |

| Row | Outcome | Executed | Class counts from TRX |
|---|---|---:|---|
| CP-1 | green | 34 | C0682CorrectionTests 34 |


```text
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, empty) 00:00:53.7656934
CP-1 Passed Send_now_twice_after_refused_enter_never_retypes_an_unconfirmed_correction 00:00:10.7500795
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, stale) 00:00:15.5126493
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, paste) 00:00:13.9072857
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, unreadable) 00:00:16.3726063
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(ClaudeCode, draft) 00:00:14.2733832
CP-1 Passed Correction_repeats_enter_only_for_our_remaining_paste(Codex, empty) 00:00:11.8962798
CHECKPOINT CP-1 commit=d85727c1b682fc2d91a18f2411fc74eea3d891c6 build=ok filter=/*/*/(C0682CorrectionTests*)/* executed=34 passed=34 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-140452-65b1/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=d85727c1b682fc2d91a18f2411fc74eea3d891c6 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=356.521s wall=356.534s
PHASES CP-1 slotWait=37s build=37.5886134s startup=5.4015696s testsWall=344.4131481s teardown=2.5812574s hostWall=352.3959751s
BUDGET wall=435.766s execution=398.719s admissionOnly=37.046s
```

## Complete production diff

```diff
diff --git a/server/Application/Services/AgentSessionRuntime.cs b/server/Application/Services/AgentSessionRuntime.cs
index d7c3a89feb..535c2ffd3e 100644
--- a/server/Application/Services/AgentSessionRuntime.cs
+++ b/server/Application/Services/AgentSessionRuntime.cs
@@ -2341,7 +2341,7 @@ public sealed partial class AgentSessionRuntime

     public async Task SendInputAsync(
         Guid sessionId, string input, CancellationToken ct, bool trackManualTurn = true, RunnerTaskLaunch? taskLaunch = null,
-        bool correction = false)
+        bool correction = false, string? expectedComposer = null)
     {
         if (string.IsNullOrEmpty(input)) return;
         await using var scope = _scopeFactory.CreateAsyncScope();
@@ -2349,6 +2349,8 @@ public sealed partial class AgentSessionRuntime
             ?? throw new NotFoundException(nameof(AgentSession), sessionId);
         if (session.AgentKind != AgentKind.ClaudeCode)
         {
+            if (expectedComposer is not null)
+                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
             await SendInteractiveInputAsync(sessionId, input, ct, trackManualTurn, taskLaunch);
             return;
         }
@@ -2359,6 +2361,10 @@ public sealed partial class AgentSessionRuntime
         for (var attempt = 1; ; attempt++)
         {
             var (observation, screen) = await ObserveDialogScreenAsync(sessionId, ct);
+            // Bind a repeated Enter to the same observation as the conditional write, including stale retries.
+            if (expectedComposer is not null && (screen is null || !ClaudeScreen.TryReadComposer(screen, out var draft)
+                || !ComposerDeliveryEvidence.WholeBodyEquals(expectedComposer, draft)))
+                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
             var request = ProviderDialogObservationService.Request(observation, sessionId, generation, input)
                 with { TaskLaunch = taskLaunch };
             if (first is not null && (first.RuntimeEpoch != observation!.RuntimeEpoch
diff --git a/server/Application/Services/SessionMessageQueueService.cs b/server/Application/Services/SessionMessageQueueService.cs
index ac4d5cf294..85f8183a4d 100644
--- a/server/Application/Services/SessionMessageQueueService.cs
+++ b/server/Application/Services/SessionMessageQueueService.cs
@@ -1840,7 +1840,8 @@ public sealed partial class SessionMessageQueueService
                 if (typed && ComposerStillHoldsTypedBody(reading.Finding)
                     && !DeliveryGenerationChanged(message, SessionGeneration.Normalize(session.StartedAt)))
                 {
-                    await EnterOnlyConfirmLockedAsync(store, sessionId, [message], message.Body, ct, ceilings);
+                    await EnterOnlyConfirmLockedAsync(store, sessionId, [message], message.Body, ct, ceilings,
+                        sendingCorrectionNow: correction);
                     return await ReconciledQueueAsync(sessionId, message, ct);
                 }
                 if (reading.Finding != TypedComposerFinding.Clear)
@@ -3886,13 +3887,24 @@ public sealed partial class SessionMessageQueueService
         return FlushResult.Nothing;
     }

+    private static bool CanRetryEnter(AgentKind? kind, string screen, string body, bool correction, out string? draft)
+    {
+        draft = null;
+        if (kind != AgentKind.ClaudeCode || !ClaudeScreen.TryReadComposer(screen, out draft))
+            return !correction; // Ordinary overflow has its own CARD-2742 reading.
+        if (draft.StartsWith("[Pasted text #", StringComparison.Ordinal) && body.Contains('\n'))
+            return draft.EndsWith($" +{body.Count(c => c == '\n')} lines]", StringComparison.Ordinal);
+        return correction ? ComposerDeliveryEvidence.WholeBodyEquals(body, draft)
+            : ComposerDeliveryEvidence.IsVisible("", draft, body);
+    }
+
     private async Task<FlushResult> EnterOnlyConfirmLockedAsync(
         ISessionMessageQueueStore store,
         Guid sessionId,
         IReadOnlyList<SessionQueuedMessage> run,
         string body,
         CancellationToken ct,
-        PtyDeliveryCeilings ceilings)
+        PtyDeliveryCeilings ceilings, bool sendingCorrectionNow = false)
     {
         foreach (var message in run)
             if (!await SupervisionInputCurrentAsync(store, message, ct)) return FlushResult.Nothing;
@@ -3917,12 +3929,8 @@ public sealed partial class SessionMessageQueueService
         if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } before)
             return FlushResult.Nothing;

-        // A readable box showing unrelated text is a private draft. Use the same paste
-        // evidence as the initial write. Overflow has its own CARD-2742 reading.
-        if (kind == AgentKind.ClaudeCode && ClaudeScreen.TryReadComposer(before.RenderedScreen, out var draft)
-            && (!ComposerDeliveryEvidence.IsVisible("", draft, body)
-                || draft.StartsWith("[Pasted text #", StringComparison.Ordinal) && body.Contains('\n')
-                    && !draft.EndsWith($" +{body.Count(c => c == '\n')} lines]", StringComparison.Ordinal)))
+        var correction = IsCorrection(head);
+        if (!CanRetryEnter(kind, before.RenderedScreen, body, correction, out var draft))
             return FlushResult.Nothing;

         var submitBaseline = await SettlePostEvidenceAsync(sessionId, ct);
@@ -3943,7 +3951,7 @@ public sealed partial class SessionMessageQueueService
         try
         {
             await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: await TaskLaunchForAsync(store, head, ct),
-                correction: kind == AgentKind.ClaudeCode && IsCorrection(head));
+                correction: correction, expectedComposer: correction ? draft : null);
         }
         catch (Exception ex) when (IsHerdrUnreachable(ex))
         {
@@ -3958,6 +3966,15 @@ public sealed partial class SessionMessageQueueService
             return FlushResult.Nothing;
         }

+        if (sendingCorrectionNow)
+        {
+            // A working Claude can queue this Enter until the tool finishes. Keep the original attempt floor.
+            head.Status = QueuedMessageStatus.Sent;
+            head.SentAt = UtcNow();
+            ClearAttemptVerdict(head);
+            await store.SaveAsync(CancellationToken.None);
+        }
+
         _logger.LogInformation(
             "Enter-only recovery for {Count} message(s) on session {SessionId}: the composer still "
             + "holds the typed body, so nothing is re-typed",
@@ -3969,7 +3986,7 @@ public sealed partial class SessionMessageQueueService
             outcome = await WaitForTranscriptConfirmAsync(
                 sessionId, body, baseline, submitBaseline.Sequence, before.RenderedScreen, kind,
                 ct, ceilings, unobservableFrom, firstInputDeadlineAt: FirstInputDeadline(run), pointerAttempt: pointerAttempt,
-                resumeNote: StandingResumeNote.IsNote(head), correction: IsCorrection(head));
+                resumeNote: StandingResumeNote.IsNote(head), correction: correction);
             outcome = outcome with { PointerConsumed = pointerAttempt is not null };
         }
         catch (OperationCanceledException) when (ct.IsCancellationRequested)
@@ -4015,6 +4032,8 @@ public sealed partial class SessionMessageQueueService
             return FlushResult.Failed;
         }

+        if (sendingCorrectionNow && outcome.Verdict == DeliveryVerdict.NoTranscriptRecord)
+            throw new ConflictException(SendNowHold("Typed but unconfirmed. Do not resend", head.CreatedAt));
         if (outcome.Verdict == DeliveryVerdict.BackendUnreachable)
             return FlushResult.Nothing;

@@ -4792,12 +4811,8 @@ public sealed partial class SessionMessageQueueService
     /// record is written once, waiting will not grow it, and another Enter would submit
     /// whatever is now in the composer — not repair the splice.
     ///
-    /// The retry is ENTER-ONLY and this is not negotiable. If the first Enter really did submit,
-    /// the composer is empty and a re-press is a no-op (the documented <c>VerifiedSubmitOptions</c>
-    /// contract the boot path has relied on since 2026-08-08); the per-session queue lock guarantees
-    /// no OTHER body can be standing in the composer for a re-press to submit. Re-TYPING the body
-    /// would be the one move that can double-send to a human, so nothing here does it — and the
-    /// redelivery path that could (slice 3) late-confirms before it types.
+    /// The retry is Enter-only. On a working turn an empty Enter can force queued input,
+    /// so only a correction still visible in Claude's composer permits another Enter.
     ///
     /// Both measured shapes resolve here: a swallowed Enter gets a re-press that submits the body
     /// still held in the composer, and a stale-body submit produces a record whose text FAILS the
@@ -4819,6 +4834,8 @@ public sealed partial class SessionMessageQueueService
         var reEnterAfter = TimeSpan.FromSeconds(Math.Max(0, _verification.ReEnterIntervalSeconds));
         var lastEnter = UtcNow();
         var entersSent = 1; // the caller's submitting Enter
+        string? expectedComposer = null;
+        var canRetry = !correction || CanRetryEnter(kind, screenBeforeSubmit, body, correction, out expectedComposer);
         var sawSequenceAdvance = false;
         var sawPositiveSubmit = false;
         var workingLatched = false;
@@ -5019,9 +5036,9 @@ public sealed partial class SessionMessageQueueService
             // Re-press when the submit may have been swallowed. On the unobservable path, once
             // sequence has advanced the screen already shows a submit happened — further Enters
             // cannot help transcript confirmation (and would break the measured empty-composer
-            // contract only if something else stood in the composer). Observable path keeps today's
-            // schedule unconditionally (stale-body recovery needs the re-press even after a redraw).
-            var mayReEnter = entersSent < _verification.SubmitAttempts
+            // contract only if something else stood in the composer). Ordinary messages keep
+            // their observable retry schedule even after a redraw.
+            var mayReEnter = canRetry && entersSent < _verification.SubmitAttempts
                 && UtcNow() - lastEnter >= reEnterAfter
                 && (observable || !sawPositiveSubmit);
             if (mayReEnter)
@@ -5056,9 +5073,7 @@ public sealed partial class SessionMessageQueueService
                 else
                 {
                     _logger.LogInformation(
-                        "No transcript record yet for the delivery to session {SessionId}; pressing Enter again "
-                        + "(attempt {Attempt} of {Max}). This never re-types the body — if the first Enter did "
-                        + "submit, the composer is empty and this is a no-op",
+                        "No transcript record yet for session {SessionId}; trying Enter again (attempt {Attempt} of {Max})",
                         sessionId, entersSent + 1, _verification.SubmitAttempts);
                     // CARD-0693: never the attempt's first write (the caller's Enter went first), so
                     // an unreachable runner propagates rather than refunding the attempt.
@@ -5068,10 +5083,16 @@ public sealed partial class SessionMessageQueueService
                     // stale refusal whose sequence has not moved, still leaves this method.
                     try
                     {
-                        await _runtime.SendInputAsync(sessionId, "\r", ct, correction: correction);
+                        await _runtime.SendInputAsync(sessionId, "\r", ct, correction: correction,
+                            expectedComposer: expectedComposer);
                         entersSent++;
                         lastEnter = UtcNow();
                     }
+                    catch (ProviderDialogInputRefusedException) when (correction)
+                    {
+                        // Keep polling for the receipt without pressing Enter again.
+                        canRetry = false;
+                    }
                     catch (ProviderDialogInputRefusedException ex)
                         when (ex.Reason == ConditionalInputOutcomes.StaleObservation)
                     {
```
