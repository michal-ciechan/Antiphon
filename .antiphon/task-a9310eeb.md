# CARD-0682 after round 2

B1 and N1 reproduced and passed after repair. All 33 Linux Final rows passed at 981041680843e6cf759ad51b1fc15f8c760d3270. Review round 3 is next. Integration remains open because the merge simulation conflicts on the generated index.

## Scope and diff

The task base is 5b978cecd4606b76a8f79975e6a671b287a9ef3e. The original production base is dc423d00d0962e40e69269eb3f57e45267ecafd9. Git shortstat for scripts, server and src, including server/Bundles, gives the following sizes.

| Range | Files | Added | Removed | Changed lines |
|---|---:|---:|---:|---:|
| Original base to round 2 | 15 | 261 | 70 | 331 |
| Original base to repaired source | 16 | 239 | 65 | 304 |
| Round 2 to repaired source, production | 3 | 76 | 93 | 169 |
| Round 2 to repaired source, including tests and index | 5 | 207 | 102 | 309 |

The queue service alone went from +149/-43 to +124/-36 against the original base. The production change lost 27 changed lines overall and the queue service lost 32. The repair touches one extra production file for the live receipt query. The last section includes the exact five-file patch, excluding this later report-only commit. The report is the only additional path at the published tip.

## What changed

- CARD-0682 after Review 85f80d2f-918e-4340-84f9-c76256fc742c. The invariant is one marked queue row, one body write and one actual submission. A matching transcript record past the attempt floor confirms receipt. An enqueue event, partial prompt or redraw cannot do that job.
- The three calls to CorrectionInComposerAsync and the helper itself are gone from server/. Pending retries and interrupted attempts use the existing queue composer classification, generation and attempt gates. Swallowed Enter uses the ordinary bounded confirmation loop. Manual promotion can finish a typed Claude row with the same EnterOnlyConfirmLockedAsync. It consults prior transcript evidence before writing. A refused Enter with no submission takes the queue's existing failure path. Body and Enter still use conditional writes with the existing bounded retries on stale output. New correction bodies still require an empty composer.
- The shared Enter-only path uses the existing snapshot and rendering evidence to hold a private plain draft and checks the displayed count for a collapsed multiline paste. This adds no snapshot or durable identifier. A placeholder alone does not uniquely identify clipboard contents. A different paste substituted in the same generation with an indistinguishable rendering and line count remains ambiguous. The two foreign controls exercise a draft before the first write and one after relaunch. Outside writes to owned worktree and evidence paths are unsupported.
- A typed Claude correction with no receipt yet stays Sent with a null verdict. The existing transcript action now handles QueuedUserPrompt as well as UserPrompt, and its outstanding-refinement query includes Claude task-input keys. The application checks the refinement header and key so ordinary replies cannot be confirmed by this path. Matching uses the ordinary prompt candidates with exact comparison for the marked body. This covers a receipt ingested while the turn is still active beyond the ordinary interrupted-attempt discovery window. It does not expand the age window for recovering a crash without a receipt.
- No new route, queue state, setting, table, migration, OS branch or startup change. Restart impact is server only. GET /api/runner-defaults and /api/session-runners returned HTTP 200. No pin, external delegate input, landing, restart or deployment.
- Original Code and landing owner c60d77e8-f489-47c4-8501-0c5571474798. Repair a9310eeb-bb94-44aa-b5d6-94bfa81c3ce1 on feat/card-task-a9310eeb in /work/worktrees/ws-26-d9. The desktop counterpart C:\Antiphon\worktrees\card-task-a9310eeb was not used.
- Assignment .antiphon/inbox/613e39f3-3aa3-48b5-87ec-30a72345b8a3.md. No separate CARD-0682 plan, numbered V-n/R-n, manual live acceptance or PC-n/variant list was supplied or found. No positive controls executed, restored or credited. All controls stay pending for method-scoped SourceLanding Mutation commissioned by the caller. Zero named variants, no bound pack or unbound candidate. Prior evidence in .antiphon/task-c60d77e8.md and .antiphon/task-1a1b6e28.md remains unchanged, including the six original held-sync comparison failures, previous roster correction and Review's Interim scope.
- The red checkpoint ran on bb569245f0ec4c9fa86b8f6405286c95b607ead4. B1 failed at the missing submission for flush and interrupted Sent and at HTTP 409 for swallowed Enter and send-now. N1 failed at the stale status following a late complete record. Both foreign controls passed. Final CP-1 passed these seven and all 20 prior cases. The attempted deliveries used one actual body write, three stale refusals or one swallowed Enter as applicable, and one submission. The late case retained the waiting indication through an incomplete prompt, then observed LateConfirmed and no waiting indication after a complete one at 65 minutes without turn end.
- Implementation 1fcb963a5e3679264b15ecf49fc0850209c515f7. Index regeneration through scripts/antiphon build-slot --label card0682-index -- scripts/antiphon regenerate-derived-impact-index had slot=granted waited=52s held=52s. The wrapper warned that its CPU cap does not automatically apply to a non-dotnet driver. The tool built its own helper. Committed source including that index 981041680843e6cf759ad51b1fc15f8c760d3270. Red and Final used scripts/antiphon checkpoints run with the corresponding full expected SHA and runner-local manifests .antiphon/a931/red.md and .antiphon/a931/final.md. The checkpoint tool acquires build and row slots itself. No other direct build or test driver. No timeout or assertion was relaxed.
- Explicit impact matches were codex-real-cli-boot, e2e-unknown-input-hold, input-delivery-uncertainty, layering-guard, persistence-model-checks and test-fixture-cleanup. The migrations downgrade selector did not match. No whole assembly or Unit lane. The broader derived reader expansion is separate from matching table globs. Capped paths had 143 further readers for AgentSessionRuntime, 130 for SessionMessageQueueService and 92 for SessionMessageQueueStore.Queue, with overlaps. The release backstop owns the uncapped expansion.

## Verification and remaining work

- Run 20261226-113238-9e42 passed 1,914 and failed zero, with 9 additional Windows-only skips. CP-1 to CP-18 cover the direct and adjacent classes, matched impact rules and selected guards. CP-19 to CP-30 are the full 12 repository invariant filters resolved at the tested SHA, all 808 passed. CP-31 through CP-33 cover the CARD-0132 note and prompt-span classes, the runner dialog guard and queue service. CARD-0132 also has CP-6 and CP-15, CARD-1505 has CP-5 and CARD-2742 has CP-5, CP-18 and CP-32. CP-12 passed 22 model cases, two transcript-summary migration invariant cases and three store cases. No downgrade run was selected.
- The six Antiphon.Tests policy classes total 58 passes in CP-9 and CP-30. The same rows also include 11 MechanicalPcContractTests, five TaskPlatformGuidanceTests and 13 C1729LayeringGuardTests for an 87-case union. CP-29 includes TestFixtureCleanupGuardTests. The real boot pointer canary passed in CP-10. There was one transient owner lookup HTTP 502 in the executor log. The executor completed normally and the run, all builds and all rows recorded verified provenance. No repetition for load or flakiness.
- The current range's Windows filters are Antiphon.Tests AgentSessionServiceIntegrationTests, SessionMessageQueueGrokPtyIntegrationTests, SessionMessageQueuePtyIntegrationTests and SessionQueueReceiptPlumbingTests plus Antiphon.E2E AgentTaskLandDeliveryE2ETests.C488_ReviewDeliveryCrashMatrix_Batch4*. CP-17 also owes the nine CodexComposerContractTests(real) variants below. Earlier CARD-0682 scopes additionally owed GrokDelegateEndToEndTests, Card1277PtyHostFixtureTests, the explicit headed CodexBootWedgeProbeTests, 12 CodexContractTests(real) variants and DelegationReportFormatterTests.reported_repository_paths_normalize_relative_and_absolute_windows_forms. No native Windows pass claimed.
- The Linux merge-tree check after fetching origin/master at 66d8c8e55e045d128627e185e03b841834e7cf79 exited 1 on tests/derived-impact-index.json only. Source files merged automatically. Code has no authority to integrate master. Merge must regenerate the index from the combined source and obtain a clean result. The separate publication check in the caller report covers this report commit too.
- R1 requires the orchestrator to commission Debug for Final run 20261226-113238-9e42. Debian GNU/Linux 12, 24 cores, load 33.97 / 32.22 / 30.98 at 11:37:05 UTC and 26.05 / 22.43 / 24.10 at 12:06:24. Exact source and filters below. Budget wall 3,069.860 s, execution 2,586.884 s and admission-only 482.975 s. Twenty builds with at most one in progress and up to two test rows in parallel. Sum of individual waits was 1,688 s for builds and 2,186 s for rows, overlapping each other and execution. CP-4 wall 451.7 s including 230 s wait, CP-3 363.9 s with 202 s wait, CP-1 349.6 s including 334.1 s of test wall. No row ran over 30 minutes. Investigate fixture startup and slot contention. No subdelegation from Code.

### CP-17 skipped on Linux

- Composer_is_drawn_between_full_width_rules(real)
- Typed_pointer_is_whole_in_the_composer_before_Enter(real)
- Production_launch_submits_on_the_first_separate_Enter(real)
- Large_typed_body_lands_after_settle_and_Enter_only_retries(real)
- Bracketed_paste_lands_whole_as_the_body_not_a_placeholder(real)
- Raw_CRLF_body_lands_as_one_prompt_with_doubled_newlines(real)
- Typed_LF_body_lands_byte_identical(real)
- Body_and_CR_in_one_write_lands_after_Enter_only_retries(real)
- Enter_on_an_empty_composer_submits_nothing(real)

## R11

1. Each added case starts zero CLI, shell, Git or PTY child processes, including setup and cleanup. HTTP and terminal writes are in-process. Host PostgreSQL infrastructure is separate. No per-process Windows multiplier or separate design budget for these cases.
2. The existing PhoneHomeOutageHarness clones isolated schemas with shared database infrastructure. Each case still creates its own HTTP host and runtime with a session-bound queue and fake adapter. This repeats startup work. Reusing the web host across these fixtures would need separation of the per-session adapter, injected queue and connection string. R1 should include this cost.
3. The real HTTP route creates the marked correction. The interrupted test then stamps the original Sent claim directly. There is no shell replay.
4. A single multiline body discriminates paste, separate Enter and submission. Two generation controls distinguish no previous attempt from an attempt bound to a different session generation. The late test uses one partial record and one complete record to distinguish those receipts.
5. No added test sleep. The queue clock advances ten minutes for interrupted recovery or 65 minutes for the late receipt. Conditional-admission and input hooks control the race, and the test explicitly drains the transcript action. The real confirmation loop polls on the harness clock.
6. The assertions cover HTTP outcomes, row identity, number of attempts, typed input, submitted bodies, confirmation and visible status. Command output stays in DelegateCommandTests.
7. A second row or status read follows a different queue or transcript state. Enter-only admission uses its existing snapshot. The stale-observation retry reads again only after a conditional refusal.
8. The sent-refinement query narrows by session, status, verdict and conversation key. It uses the existing unlocked presence and locked tracked read with one candidate query per outstanding refinement. Status itself does not scan the transcript. There is no per-item tree scan in the cases.
9. The existing MessageQueue serialization and per-session lock protect the state transitions. Independent rows can overlap within the checkpoint scheduler. PTY rows run alone.
10. The new cases introduce no child-process limiter. The real CLI canary and existing process-spawning tests keep their project limits.
11. Red used one build. Final shared each native project build across the rows with that source and properties. No custom output or second worktree.
12. The TRX audit joins each result to its test method and class, verifies all named filter operands executed and checks namespace membership for the invariant filters. Per-class counts below include skips. The CHECKPOINT executed counts exclude skips. Phase durations not attributed by the tool, including individual external calls, remain unknown.

## Checkpoint evidence

### 20261226-112020-2008

Tested bb569245f0ec4c9fa86b8f6405286c95b607ead4 in /work/worktrees/ws-26-d9 on feat/card-task-a9310eeb. Run, build and row observations verified at both ends. Native outputs. Head mode, tracked files clean.

| Producer | Project | Build seconds | Slot | Wait seconds |
|---|---|---:|---|---:|
| bin-b1 | tests/Antiphon.Server.PhoneHome.Tests | 111.52 | granted | 0 |

| Row | State | Wall seconds | TRX classes and total cases including skips |
|---|---|---:|---|
| CP-1 | red | 124.8 | C0682CorrectionTests 7 |

```text
CHECKPOINT CP-1 commit=bb569245f0ec4c9fa86b8f6405286c95b607ead4 build=ok filter=/*/*/C0682CorrectionTests/(Collapsed_correction_finishes_the_original_paste_with_enter_only*)|(Foreign_paste_cannot_authorize_a_correction*)|(Late_queued_prompt_clears_status_during_the_same_turn_even_after_an_hour*) executed=7 passed=2 failed=5 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-112020-2008/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=bb569245f0ec4c9fa86b8f6405286c95b607ead4 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-1 slotWait=0s build=111.5239458s startup=2.6689523s testsWall=115.2095447s teardown=2.3941832s hostWall=120.2726797s
BUDGET wall=245.274s execution=245.274s admissionOnly=0.000s
```
### 20261226-113238-9e42

Tested 981041680843e6cf759ad51b1fc15f8c760d3270 in /work/worktrees/ws-26-d9 on feat/card-task-a9310eeb. Run, build and row observations verified at both ends. Native outputs. Head mode, tracked files clean.

| Producer | Project | Build seconds | Slot | Wait seconds |
|---|---|---:|---|---:|
| bin-c682b-1 | tests/Antiphon.Server.PhoneHome.Tests | 98.54 | granted | 32 |
| bin-c682b-2 | tests/Antiphon.Server.SessionQueue.Tests | 27.85 | granted | 199 |
| bin-c682b-3 | tests/Antiphon.Tests | 189.87 | granted | 120 |
| bin-c682b-12 | tests/Antiphon.Server.Persistence.Tests | 18.03 | granted | 186 |
| bin-c682b-13 | tests/Antiphon.Server.Hosting.Tests | 19.57 | granted | 183 |
| bin-c682b-14 | tests/Antiphon.Server.Attention.Tests | 37.26 | granted | 145 |
| bin-c682b-15 | tests/Antiphon.Tests.Tui | 33.31 | granted | 137 |
| bin-c682b-16 | tests/Antiphon.Tests.Scripts | 21.47 | granted | 73 |
| bin-c682b-17 | tests/Antiphon.Agents.Codex.Tests | 22.48 | granted | 109 |
| bin-c682b-18 | tests/Antiphon.Agents.Pty.Tests | 31.58 | granted | 127 |
| bin-c682b-20 | tests/Antiphon.E2E | 36.73 | granted | 43 |
| bin-c682b-21 | tests/Antiphon.GitInProcess.Tests | 21.66 | granted | 41 |
| bin-c682b-22 | tests/Antiphon.MarkdownPdf.Tests | 9.21 | granted | 171 |
| bin-c682b-23 | tests/Antiphon.Messaging.Tests | 16.93 | granted | 32 |
| bin-c682b-24 | tests/Antiphon.PtyHost.Tests | 23.79 | granted | 5 |
| bin-c682b-25 | tests/Antiphon.Resilience.Tests | 21.30 | granted | 5 |
| bin-c682b-26 | tests/Antiphon.Server.Git.Tests | 16.23 | granted | 27 |
| bin-c682b-27 | tests/Antiphon.SessionRunner.Tests | 30.61 | granted | 25 |
| bin-c682b-28 | tests/Antiphon.Tests.AssemblyCensus | 55.68 | granted | 28 |
| bin-c682b-29 | tests/Antiphon.Tests.Invariants | 13.40 | granted | 0 |

| Row | State | Wall seconds | TRX classes and total cases including skips |
|---|---|---:|---|
| CP-1 | green | 349.6 | C0682CorrectionTests 27 |
| CP-4 | green | 451.7 | PhoneHomeImmediateSendTests 13, PhoneHomeOutageMentionTests 8, PhoneHomeQueuedTurnTests 18, PhoneHomeStrandedQueueTests 16 |
| CP-2 | green | 195.7 | SessionMessageQueueCodexPointerTests 29, SessionMessageQueueInterruptedAttemptTests 25, SessionMessageQueueUnreadableDialogTests 7 |
| CP-5 | green | 275.6 | C2742OverflowRecoveryTests 6, C2742RefundedTypingTests 4, C2742SwallowedEnterTests 4, C2742UnconfirmedTypingAlarmTests 5, SessionMessageQueuePhoneHomeDropTests 5, SessionMessageQueueWedgedHeadTests 62 |
| CP-3 | green | 363.9 | ClaudeDialogDeliveryTests 2, AgentTaskInputFallbackTests 13, AgentTaskInputSpillTests 15, AgentTaskMidTurnRefineTests 39, AgentTaskRefineTests 9, AgentTaskCheckSweepTests 39 |
| CP-6 | green | 328.3 | SessionMessageQueueDeliveryVerificationTests 127 |
| CP-7 | green | 220.4 | AgentSessionRuntimeBoundedReadTests 18, AgentSessionRuntimeTests 63, AgentTaskCheckServiceUnitTests 2 |
| CP-8 | green | 221.4 | LandRefusalDeliveryWitnessTests 24, CodexCliObservationGapTests 10, GrokRulesReadyOrderingTests 5, GrokRulesCompactionRecoveryTests 11, StandingSessionSwitchConcurrencyTests 31 |
| CP-10 | green | 102.9 | CodexBootPointerCanaryTests 1 |
| CP-9 | green | 293.0 | SlowTestTripwireTests 2, DerivedImpactIndexTests 26, SlowTestRegistryMergeTests 5, TestClassificationPolicyTests 45 |
| CP-11 | green | 69.6 | AgentTaskReplyIntegrationTests 1 |
| CP-12 | green | 126.9 | Phase9AgentTaskReplyStoreTests 2, Phase9SessionMessageQueueStoreTests 1, AppDbContextModelTests 22, SessionTranscriptSummaryMigrationInvariantTests 2 |
| CP-13 | green | 154.7 | SessionQueueAbandonTests 22 |
| CP-15 | green | 118.2 | TranscriptNormalizerTests 38 |
| CP-14 | green | 246.9 | AttentionServiceTests 173 |
| CP-16 | green | 82.6 | DelegateCommandTests 15 |
| CP-17 | green | 190.1 | CodexStartupReadinessTests 32, CodexComposerContractTests 18 |
| CP-18 | green | 66.9 | C2742OverflowedComposerTests 7 |
| CP-19 | green | 25.9 | ConPtyEnvironmentIsolationGuardTests 6, ProcessSpawnLimitInvariantTests 1, TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3, LiveClaudeExecutableWiringInvariantTests 1, LiveClaudeEvidenceWiringInvariantTests 3, LiveClaudeInventoryTests 1 |
| CP-20 | green | 42.1 | TestClassificationGuardTests 1, AntiphonAppFixtureHostPathInvariantTests 1 |
| CP-21 | green | 63.5 | GitInProcessAssemblyTests 3 |
| CP-22 | green | 28.6 | FakeBrowserSolutionInvariantTests 1 |
| CP-23 | green | 15.2 | PublishWorkflowSanityTests 2, TestClassificationGuardTests 1 |
| CP-24 | green | 7.4 | TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3 |
| CP-25 | green | 22.6 | ResilienceAssemblyTests 2 |
| CP-26 | green | 31.8 | ServerGitAssemblyTests 3 |
| CP-27 | green | 20.7 | C0824WorkspaceSlotTimeoutBudgetTests 82, WindowsShellGuardAuditTests 3, PtyHostDeploymentGuardTests 3, TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3 |
| CP-28 | green | 49.8 | CensusAssembliesTests 3, CheckpointAssemblyGuardTests 5, CheckpointLaneCensusTests 3, RepositoryInvariantRosterTests 3, LiveClaudeCoreRosterTests 1, HistoricalCheckpointCaseSelectionTests 1 |
| CP-29 | green | 183.3 | AgentContextContractTests 10, AntiphonTestsProjectReferenceGuardTests 7, AppHostBrokerSourceGuardTests 2, BlockedTaskParkProjectionTests 2, BootstrapCheckInvariantTests 1, Card1451PlanFoldTests 4, AdditiveMigrationRuleWitnessTests 8, CheckpointTaskScriptInvariantTests 1, CheckpointToolProjectContractTests 11, BuildSlotClientClockGuardTests 12, CodexRunnerBoundaryGuardTests 5, CodexBoundaryGuardTests 5, CommitOnSettleDocumentationTests 2, CheckpointRepeatDocumentationTests 1, CustodyHelperContractTests 11, CardFilePrivacyDocumentationTests 1, DelegationAllowedRootsFileTests 1, DelegationHarnessCensusTests 7, DirectoryBuildRspTests 2, DispatchBaseWarningRosterTests 11, DistillerCommandInvariantTests 1, DockerDeliveryObservationInvariantTests 1, DockerStackDocumentationTests 22, DotnetToolManifestContractTests 2, E2EArtifactPathGuardTests 6, E2ECopyOwnedPtyHostAppHostContractTests 1, CardFileRepositoryTryKillTests 1, HerdrBoundaryGuardTests 4, EvidencePolicyWorkflowTests 4, HerdrRunnerBoundaryGuardTests 5, Grok47RoutingNameCensusTests 1, HostedPumpCancellationGuardTests 10, KeepSixCommandInvariantTests 1, KeepSixDocumentationTests 3, MergeArtifactGuardTests 2, MidTurnInterruptDocumentationTests 1, OrchestratorInstructionsGuidanceTests 6, LandGraphAuditProjectInstanceTests 1, LinkedTestHelperClosureTests 3, PackageVersionPinContractTests 2, OsWitnessCheckInvariantTests 1, PipelineHandoffRouteDocumentationTests 4, PlanCoverageBindingInvariantTests 3, PipelineDefinitionDocumentationTests 1, PerTaskFinalUnitLaneWitnessTests 1, PostgresPoolConfigurationTests 1, PostgresSnapshotJobInvariantTests 1, ProviderEndpointProjectionInvariantTests 2, PublishedRoutingDocumentationTests 9, PtyHostReaperInvariantTests 1, ReleaseBranchModelDocumentationTests 5, RepairSourceDocumentationTests 3, RepositoryChildRecoveryCommandInvariantTests 1, ReviewTestQualityChecklistWitnessTests 4, RunnerDrainScriptInvariantTests 1, RunnerPushCredentialDocsTests 1, RunnerSlotsCommandInvariantTests 1, RunnerReadSourcePinTests 1, SeedSmokeTargetingPackContractTests 4, Server2PostgresDeployInvariantTests 1, ServerRepositoryMirrorsInvariantTests 1, StableBuildOutputDocumentationTests 39, SessionRunnerGrokLineEndingContractTests 1, StandingPipelinePolicyDocumentationTests 12, LinuxOnlyExpectedSkipClosureTests 1, TestDataPruneCommandInvariantTests 1, WatchedTestRunInvariantTests 1, WhyMissedWriteUpContractTests 1, PostgresConnectionPolicyGuardTests 6, RcProjectCategoryCatalogTests 1, RepositoryMutationLeaseInvariantTests 1, SelectorLineEndingAttributeTests 1, ShellFixtureLineEndingContractTests 2, TestProjectSolutionMembershipTests 3, TrackedPathCaseCollisionInvariantTests 2, ProcessSpawnTimeoutPolicyTests 2, TestFixtureCleanupGuardTests 1, ExpectedPlatformSkipClosureTests 1 |
| CP-31 | green | 67.4 | TranscriptPromptSpanUnitTests 14, PolledCompletionNoteShrinkTests 8 |
| CP-32 | green | 13.2 | ClaudeDialogInputGuardTests 18 |
| CP-30 | green | 282.6 | BootStallDocumentationTests 5, BuildOutputNestingTests 18, PhoneHomeCompletedCardTransportInvariantTests 1, AwayDigestSendInvariantTests 1, C0824TransportLimiterTests 10, CheckpointManifestDocumentationTests 10, D2AdvisoryDocumentationTests 7, AreaMapContractTests 6, CodexRootExecContractInvariantTests 2, ChannelOutboundContractTests 2, EfLambdaClockGuardTests 12, ExpectedDurationSyncTests 7, ExpectedPlatformSkipRosterInvariantTests 10, GitRepositoryProbeBoundaryTests 6, C1514LandingSplitBudgetTests 5, DerivedImpactIndexInvariantTests 3, NativeLinuxPolicyWitnessTests 3, GrokRunnerImageContractTests 26, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, LandDeliveryWaitRoutingTests 4, C1729LayeringGuardTests 13, MechanicalPcContractTests 11, LiveLaneExecutableInvariantTests 4, NativeWindowsFixtureGateTests 5, OrchestratorBundleOwnershipTests 11, PostLandMutationContractTests 30, PostLandRetrospectiveContractTests 4, ProviderEndpointDocumentationTests 3, PostgresSnapshotInvariantTests 2, RegisterPostgresSnapshotInvariantTests 1, RunnerBranchContractDocumentationTests 11, RcRosterRepairTests 3, RollingProductionMountInvariantTests 2, RcCoverageAdmissionTests 1, PlanCheckpointClassSelectionGuardTests 4, NativeLinuxPolicyWitnessMutationTests 12, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, ScriptModelSpawnLaneTests 36, Server2PostgresComposeInvariantTests 11, SequentialOverrideWordingTests 4, StandingBootDocumentationTests 3, TaskPlatformGuidanceTests 5, TestLaneCategoryGuardTests 2, SiblingInspectionDeadlineWitnessTests 1, WindowsUnitPlatformAdmissionInvariantTests 5, SessionRunnerAbsenceEvidenceDocumentationTests 1, LiveLaneInventoryInvariantTests 3, LiveLaneGateScanInvariantTests 2, TestClassificationGuardTests 1, LiveLaneFingerprintInvariantTests 1, IncrementalSelectionSoundnessInvariantTests 2, LandNonCodeSkipInvariantTests 1, RetiredTempContainerHostInvariantTests 1, TestDbFixtureLazyInitializationInvariantTests 1, VolumeRetirementPublicationInvariantTests 1, ExpectationWatchdogJobInvariantTests 1, LiveLaneIsolationInvariantTests 2 |
| CP-33 | green | 108.1 | SessionMessageQueueServiceTests 26 |

```text
CHECKPOINT CP-1 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(C0682CorrectionTests*)/* executed=27 passed=27 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-1 slotWait=32s build=98.5399892s startup=4.4317533s testsWall=334.0811429s teardown=4.2845574s hostWall=342.7974535s
CHECKPOINT CP-4 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(PhoneHomeImmediateSendTests*)|(PhoneHomeOutageMentionTests*)|(PhoneHomeQueuedTurnTests*)|(PhoneHomeStrandedQueueTests*)/* executed=55 passed=55 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-4/run.trx slot=granted waited=230s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-4 slotWait=230s build=0s startup=19.119971s testsWall=191.7255056s teardown=6.2497058s hostWall=217.0951821s
CHECKPOINT CP-2 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(SessionMessageQueueCodexPointerTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueueUnreadableDialogTests*)/* executed=61 passed=61 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-2/run.trx slot=granted waited=102s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-2 slotWait=301s build=27.8528429s startup=14.4901683s testsWall=67.5933262s teardown=7.2035832s hostWall=89.2870774s
CHECKPOINT CP-5 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(C2742SwallowedEnterTests*)|(C2742RefundedTypingTests*)|(C2742UnconfirmedTypingAlarmTests*)|(C2742OverflowRecoveryTests*)|(SessionMessageQueuePhoneHomeDropTests*)|(SessionMessageQueueWedgedHeadTests*)/* executed=86 passed=86 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-5/run.trx slot=granted waited=138s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-5 slotWait=138s build=0s startup=13.9995919s testsWall=115.2456164s teardown=2.9741239s hostWall=132.219332s
CHECKPOINT CP-3 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(AgentTaskCheckSweepTests*)|(AgentTaskRefineTests*)|(AgentTaskMidTurnRefineTests*)|(AgentTaskInputSpillTests*)|(AgentTaskInputFallbackTests*)|(ClaudeDialogDeliveryTests*)/* executed=117 passed=117 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-3/run.trx slot=granted waited=202s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-3 slotWait=322s build=189.8688501s startup=22.1763759s testsWall=128.9983866s teardown=5.1272582s hostWall=156.3020207s
CHECKPOINT CP-6 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(SessionMessageQueueDeliveryVerificationTests*)/* executed=127 passed=127 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-6/run.trx slot=granted waited=182s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-6 slotWait=182s build=0s startup=17.1482634s testsWall=123.2970169s teardown=2.497564s hostWall=142.9428441s
CHECKPOINT CP-7 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(AgentSessionRuntimeTests*)|(AgentSessionRuntimeBoundedReadTests*)|(AgentTaskCheckServiceUnitTests*)/* executed=83 passed=83 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-7/run.trx slot=granted waited=154s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-7 slotWait=154s build=0s startup=24.340328s testsWall=28.7492893s teardown=6.2413225s hostWall=59.3309397s
CHECKPOINT CP-8 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(CodexCliObservationGapTests*)/* executed=81 passed=81 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-8/run.trx slot=granted waited=81s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-8 slotWait=81s build=0s startup=21.3942634s testsWall=105.8694163s teardown=4.9362113s hostWall=132.1998908s
CHECKPOINT CP-10 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(CodexBootPointerCanaryTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-10/run.trx slot=granted waited=66s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-10 slotWait=66s build=0s startup=18.0791102s testsWall=12.6102215s teardown=2.4582361s hostWall=33.1475674s
CHECKPOINT CP-9 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(DerivedImpactIndexTests*)|(TestClassificationPolicyTests*)|(SlowTestTripwireTests*)|(SlowTestRegistryMergeTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-9/run.trx slot=granted waited=115s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-9 slotWait=115s build=0s startup=7.9051243s testsWall=166.0288129s teardown=0.3818003s hostWall=174.3157373s
CHECKPOINT CP-11 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/AgentTaskReplyIntegrationTests/C2719_settling_with_an_unread_refinement_says_so_in_the_completion executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-11/run.trx slot=granted waited=24s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-11 slotWait=24s build=0s startup=20.8974737s testsWall=13.3216406s teardown=6.1746374s hostWall=40.3937512s
CHECKPOINT CP-12 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)|(Phase9SessionMessageQueueStoreTests*)|(Phase9AgentTaskReplyStoreTests*)/* executed=27 passed=27 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-12/run.trx slot=granted waited=92s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-12 slotWait=278s build=18.0313425s startup=14.8301526s testsWall=7.8047257s teardown=5.3701535s hostWall=28.0050314s
CHECKPOINT CP-13 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-13/run.trx slot=granted waited=98s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-13 slotWait=281s build=19.5724064s startup=2.7618832s testsWall=46.2614949s teardown=3.3031959s hostWall=52.3265737s
CHECKPOINT CP-15 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/TranscriptNormalizerTests/* executed=38 passed=38 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-15/run.trx slot=granted waited=105s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-15 slotWait=242s build=33.3104455s startup=5.8907788s testsWall=0.2052752s teardown=0.7410464s hostWall=6.8370998s
CHECKPOINT CP-14 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-14/run.trx slot=granted waited=150s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-14 slotWait=295s build=37.2631471s startup=18.5331282s testsWall=64.4159714s teardown=9.8277791s hostWall=92.7768787s
CHECKPOINT CP-16 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(DelegateCommandTests*)/* executed=15 passed=15 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-16/run.trx slot=granted waited=73s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-16 slotWait=146s build=21.4682334s startup=4.1905985s testsWall=0.1225149s teardown=0.3152722s hostWall=4.628385s
CHECKPOINT CP-17 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(CodexComposerContractTests*)|(CodexStartupReadinessTests*)/* executed=41 passed=41 failed=0 skipped=9 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-17/run.trx slot=granted waited=57s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-17 slotWait=166s build=22.4790459s startup=3.8949435s testsWall=122.5751304s teardown=0.529816s hostWall=126.9998896s
CHECKPOINT CP-18 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*/(C2742OverflowedComposerTests*)/* executed=7 passed=7 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-18/run.trx slot=granted waited=59s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-18 slotWait=186s build=31.5793905s startup=2.4919885s testsWall=0.0387699s teardown=0.4862953s hostWall=3.0170535s
CHECKPOINT CP-19 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-19/run.trx slot=granted waited=0s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-19 slotWait=0s build=0s startup=4.8625205s testsWall=17.1377853s teardown=0.2950329s hostWall=22.2953384s
CHECKPOINT CP-20 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-20/run.trx slot=granted waited=35s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-20 slotWait=78s build=36.7296812s startup=2.2242478s testsWall=0.2170892s teardown=0.5014497s hostWall=2.9427866s
CHECKPOINT CP-21 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-21/run.trx slot=granted waited=38s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-21 slotWait=79s build=21.6611207s startup=3.0280183s testsWall=17.9912723s teardown=0.4651185s hostWall=21.4844089s
CHECKPOINT CP-22 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-22/run.trx slot=granted waited=22s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-22 slotWait=193s build=9.2082992s startup=2.7054535s testsWall=0.0440546s teardown=0.5215333s hostWall=3.2710414s
CHECKPOINT CP-23 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-23/run.trx slot=granted waited=8s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-23 slotWait=40s build=16.9339088s startup=2.5096689s testsWall=0.1240692s teardown=0.5354899s hostWall=3.169228s
CHECKPOINT CP-24 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-24/run.trx slot=granted waited=1s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-24 slotWait=6s build=23.7909523s startup=2.0004508s testsWall=0.2666712s teardown=0.2708203s hostWall=2.5379422s
CHECKPOINT CP-25 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-25/run.trx slot=granted waited=0s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-25 slotWait=5s build=21.3018076s startup=4.1890446s testsWall=14.4610356s teardown=0.2931716s hostWall=18.9432517s
CHECKPOINT CP-26 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-26/run.trx slot=granted waited=23s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-26 slotWait=50s build=16.231987s startup=2.1072361s testsWall=3.0009325s teardown=0.418166s hostWall=5.5263344s
CHECKPOINT CP-27 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=92 passed=92 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-27/run.trx slot=granted waited=10s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-27 slotWait=35s build=30.6123359s startup=3.3234844s testsWall=1.3913611s teardown=1.002352s hostWall=5.7171975s
CHECKPOINT CP-28 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-28/run.trx slot=granted waited=12s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-28 slotWait=40s build=55.6775606s startup=2.762009s testsWall=30.4695988s teardown=0.3324162s hostWall=33.5640238s
CHECKPOINT CP-29 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=ok filter=/*/*.Invariants/*/* executed=304 passed=304 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-29/run.trx slot=granted waited=39s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-29 slotWait=39s build=13.3994399s startup=3.4440001s testsWall=135.4664572s teardown=0.9893719s hostWall=139.8998292s
CHECKPOINT CP-31 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/(PolledCompletionNoteShrinkTests*)|(TranscriptPromptSpanUnitTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-31/run.trx slot=granted waited=0s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-31 slotWait=0s build=0s startup=32.8497514s testsWall=19.4230468s teardown=8.0991289s hostWall=60.3719271s
CHECKPOINT CP-32 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/ClaudeDialogInputGuardTests/* executed=18 passed=18 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-32/run.trx slot=granted waited=0s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-32 slotWait=0s build=0s startup=5.0612245s testsWall=0.8198804s teardown=0.633461s hostWall=6.5145656s
CHECKPOINT CP-30 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-30/run.trx slot=granted waited=13s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-30 slotWait=13s build=0s startup=25.1628647s testsWall=235.8061454s teardown=0.7608338s hostWall=261.7298437s
CHECKPOINT CP-33 commit=981041680843e6cf759ad51b1fc15f8c760d3270 build=reused filter=/*/*/SessionMessageQueueServiceTests/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261226-113238-9e42/rows/CP-33/run.trx slot=granted waited=57s dirty=0 source=981041680843e6cf759ad51b1fc15f8c760d3270 sourceState=clean buildSource=verified sourceMode=head
PHASES CP-33 slotWait=57s build=0s startup=12.8139061s testsWall=25.0262413s teardown=9.0923891s hostWall=46.9325363s
BUDGET wall=3069.860s execution=2586.884s admissionOnly=482.975s
```

## Exact patch against the assigned base

Reproduce with `git -c diff.suppressBlankEmpty=true diff --binary 5b978cecd4606b76a8f79975e6a671b287a9ef3e..981041680843e6cf759ad51b1fc15f8c760d3270`. The patch has SHA-256 1b17ea223bade6be32c988c083106e287bacce38c11ff1ca5286a0f153a32fe9.

```diff
diff --git a/server/Application/Services/AgentSessionRuntime.cs b/server/Application/Services/AgentSessionRuntime.cs
index 6fb02c39e4..d7c3a89feb 100644
--- a/server/Application/Services/AgentSessionRuntime.cs
+++ b/server/Application/Services/AgentSessionRuntime.cs
@@ -457,7 +457,7 @@ public sealed partial class AgentSessionRuntime
                     await capacity.ObserveTranscriptAsync(
                         sessionId, kind, row.IsApiError == true, ct, row.Sequence, row.StopReason);
                 break;
-            case 2 when kind == TranscriptKinds.UserPrompt || action.TriggerKind == "catchup":
+            case 2 when kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt || action.TriggerKind == "catchup":
                 if (row is not null && kind == TranscriptKinds.UserPrompt)
                     await RearmInterruptedAttemptAsync(services, sessionId, row, ct);
                 if (services.GetService<SessionMessageQueueService>() is { } refinementQueue)
diff --git a/server/Application/Services/SessionMessageQueueService.cs b/server/Application/Services/SessionMessageQueueService.cs
index b63ff2b7f4..ac4d5cf294 100644
--- a/server/Application/Services/SessionMessageQueueService.cs
+++ b/server/Application/Services/SessionMessageQueueService.cs
@@ -1756,22 +1756,16 @@ public sealed partial class SessionMessageQueueService

     // Ordinary replies share the event key. Both inline and spilled corrections carry
     // the task marker and the REFINEMENT header written by DelegationReportFormatter.
+    private static bool IsRefinementBody(string body, Guid? task = null) =>
+        DelegationReportFormatter.TryReadTaskMarkerId(body) is { } id
+        && (task is null || id == DelegationReportFormatter.Short(task.Value))
+        && body.StartsWith($"[antiphon-task:{id}] REFINEMENT", StringComparison.Ordinal);
+
     private static bool IsCorrection(SessionQueuedMessage message) =>
         message.Origin == QueuedMessageOrigin.Delegation
         && (MidTurnInterruptPolicy.IsRefinementKey(message.ConversationKey)
             || AgentTaskInputService.TryParseConversationKey(message.ConversationKey, out var task, out _)
-            && message.Body.StartsWith(DelegationReportFormatter.TaskMarker(task) + " REFINEMENT", StringComparison.Ordinal));
-
-    private async Task<bool> CorrectionComposerClearAsync(
-        Guid sessionId, AgentKind kind, SessionQueuedMessage message, CancellationToken ct) => kind switch
-    {
-        AgentKind.ClaudeCode => (await ClassifyTypedComposerAsync(
-            sessionId, kind, [(message.Id, message.Body)], ct)).Finding == TypedComposerFinding.Clear,
-        AgentKind.Grok => GrokComposerScreen.Classify(
-            (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen) == GrokComposerState.Empty,
-        _ => await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } screen
-            && DeliveryEvidenceFor(kind).CanAcceptCorrection(screen.RenderedScreen),
-    };
+            && IsRefinementBody(message.Body, task));

     private string SendNowHold(string reason, DateTime createdAt) =>
         $"{reason}. Message waiting for {Math.Max(0, (int)(UtcNow() - createdAt).TotalMinutes)} minutes.";
@@ -1834,13 +1828,32 @@ public sealed partial class SessionMessageQueueService
                 throw new ConflictException(SendNowHold(
                     "Grok cannot safely take input while working without risking interruption", message.CreatedAt));

-            if (await RecoverPointerAsync(store, sessionId, [message],
-                await CeilingsForSessionAsync(store, sessionId, ct), session.AgentKind, ct) is not null)
+            var ceilings = await CeilingsForSessionAsync(store, sessionId, ct);
+            if (await RecoverPointerAsync(store, sessionId, [message], ceilings, session.AgentKind, ct) is not null)
                 return await ReconciledQueueAsync(sessionId, message, ct);

-            if (correction && !await CorrectionComposerClearAsync(sessionId, session.AgentKind, message, ct))
-                throw new ConflictException(SendNowHold(
-                    $"{session.AgentKind} has a draft or no readable empty composer", message.CreatedAt));
+            // A manual promotion can also finish a paste left by a previous attempt.
+            var typed = WasTyped(message, session.AgentKind);
+            if (session.AgentKind == AgentKind.ClaudeCode && (correction || typed))
+            {
+                var reading = await ClassifyTypedComposerAsync(sessionId, session.AgentKind, [(message.Id, message.Body)], ct);
+                if (typed && ComposerStillHoldsTypedBody(reading.Finding)
+                    && !DeliveryGenerationChanged(message, SessionGeneration.Normalize(session.StartedAt)))
+                {
+                    await EnterOnlyConfirmLockedAsync(store, sessionId, [message], message.Body, ct, ceilings);
+                    return await ReconciledQueueAsync(sessionId, message, ct);
+                }
+                if (reading.Finding != TypedComposerFinding.Clear)
+                    throw new ConflictException(SendNowHold("Claude has a draft or no readable empty composer", message.CreatedAt));
+            }
+            else if (correction)
+            {
+                var screen = (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen;
+                if (screen is null || !(session.AgentKind == AgentKind.Grok
+                    ? GrokComposerScreen.Classify(screen) == GrokComposerState.Empty
+                    : DeliveryEvidenceFor(session.AgentKind).CanAcceptCorrection(screen)))
+                    throw new ConflictException(SendNowHold("Draft or no readable empty composer", message.CreatedAt));
+            }

             var baseline = await CaptureTranscriptBaselineAsync(store, sessionId, ct);
             ChannelPromptCorrelation.PrepareFirstAttempt(message);
@@ -1874,7 +1887,7 @@ public sealed partial class SessionMessageQueueService
             try
             {
                 outcome = await DeliverAsync(sessionId, sendNowBody, ct, baseline,
-                    correction: correction, overlayRecovery: !correction,
+                    correction: correction,
                     firstInputDeadlineAt: FirstInputDeadline([message]),
                     pointerAttempt: PointerFor(session.AgentKind, message),
                     resumeNote: StandingResumeNote.IsNote(message),
@@ -1936,19 +1949,9 @@ public sealed partial class SessionMessageQueueService
                     "Message delivery reached the transcript truncated "
                     + $"({Describe(outcome.Verdict)}). The message has been parked in the queue.");
             }
-            if (correction && outcome.Verdict != DeliveryVerdict.Delivered)
-            {
-                if (outcome.Verdict == DeliveryVerdict.NoComposerEvidence && !outcome.SubmitWithheld)
-                {
-                    // Enter was withheld. Keep the floor and attempt for composer-aware recovery.
-                    await RevertRunAsync(store, [message]);
-                    throw new ConflictException(SendNowHold("Correction not submitted, queued for recovery", message.CreatedAt));
-                }
-                // A delayed tool boundary can outlast the confirmation window. Preserve the
-                // original floor and typed attempt for transcript / Enter-only recovery.
-                throw new ConflictException(
-                    SendNowHold("Correction attempted but not confirmed by transcript. Do not resend", message.CreatedAt));
-            }
+            // Claude can consume an in-turn submission after the synchronous receipt window.
+            if (correction && session.AgentKind == AgentKind.ClaudeCode && outcome.Verdict == DeliveryVerdict.NoTranscriptRecord)
+                throw new ConflictException(SendNowHold("Typed but unconfirmed. Do not resend", message.CreatedAt));
             if (outcome.SubmitWithheld)
             {
                 // CARD-2488: the typed body keeps custody (Sent, no verdict); recovery presses Enter only.
@@ -1966,9 +1969,9 @@ public sealed partial class SessionMessageQueueService
                     await PublishQueueChangedAsync(retained, ct);
                     return retained;
                 }
-                throw new ConflictException(
+                throw new ConflictException(SendNowHold(
                     "Message delivery could not be verified — the terminal did not accept it "
-                    + $"({Describe(outcome.Verdict)}). The message has been returned to the queue.");
+                    + $"({Describe(outcome.Verdict)}). The message has been returned to the queue", message.CreatedAt));
             }

             if (AcceptedByCompleteUserPrompt(outcome))
@@ -3095,20 +3098,8 @@ public sealed partial class SessionMessageQueueService
         if (await RecoverPointerAsync(store, sessionId, run, ceilings, sessionKind, ct) is { } pointerRecovery)
             return pointerRecovery;

-        // A private draft is never evidence that a correction is ready for Enter.
-        var correction = sessionKind == AgentKind.ClaudeCode && IsCorrection(head);
-        if (correction)
-        {
-            if (!await CorrectionComposerClearAsync(sessionId, sessionKind, head, ct))
-            {
-                if (WasTyped(head, sessionKind) && !DeliveryGenerationChanged(head, sessionGeneration)
-                    && await CorrectionInComposerAsync(sessionId, sessionKind, body, ct))
-                    return await EnterOnlyConfirmLockedAsync(store, sessionId, run, body, ct, ceilings);
-                return FlushResult.Nothing;
-            }
-        }
         // CARD-2742: a refunded attempt is still a typed attempt, so the composer is read first.
-        else if (run.Any(m => WasTyped(m, sessionKind))
+        if (run.Any(m => WasTyped(m, sessionKind))
             && run.Where(m => WasTyped(m, sessionKind))
                 .All(m => !DeliveryGenerationChanged(m, sessionGeneration)))
         {
@@ -3184,7 +3175,7 @@ public sealed partial class SessionMessageQueueService
             outcome = await DeliverAsync(sessionId, body, ct, baseline, ceilings, FirstInputDeadline(run),
                 pointerAttempt: PointerFor(rulesSession.AgentKind, head, sessionGeneration),
                 resumeNote: StandingResumeNote.IsNote(head),
-                correction: correction, overlayRecovery: !correction, taskLaunch: target.TaskLaunch);
+                correction: sessionKind == AgentKind.ClaudeCode && IsCorrection(head), taskLaunch: target.TaskLaunch);
         }
         catch (OptionalBriefExpiredException)
         {
@@ -3386,7 +3377,7 @@ public sealed partial class SessionMessageQueueService
     /// </summary>
     internal async Task ConfirmSentRefinementsAsync(Guid sessionId, CancellationToken ct)
     {
-        // CARD-1188: ObserveTranscriptAsync calls this for every stored UserPrompt. The queue
+        // CARD-1188: the transcript action calls this for each stored prompt. The queue
         // lock is held across a delivery's confirm poll, so waiting here stalls the event pump
         // even when this session has nothing to confirm. The unlocked count is the skip; the
         // locked read below remains the one that writes the verdict.
@@ -3405,6 +3396,7 @@ public sealed partial class SessionMessageQueueService
             {
                 if (row.LastDeliveryBaselineSequence is not long floor)
                     continue;
+                if (!MidTurnInterruptPolicy.IsRefinementKey(row.ConversationKey) && !IsCorrection(row)) continue;
                 var match = await TryFindConfirmingRecordAsync(store, sessionId, row.Body, floor, ct);
                 if (!match.Complete)
                     continue;
@@ -3489,14 +3481,13 @@ public sealed partial class SessionMessageQueueService
             if (StandingResumeNote.IsNote(m) && (currentGeneration is not { } noteGeneration
                 || !SessionGeneration.Equal(m.LastDeliveryGeneration, noteGeneration))) continue;
             var correction = IsCorrection(m);
-            var queuedCorrection = kind == AgentKind.ClaudeCode && correction;
-            var requirePrompt = StandingResumeNote.IsNote(m) || correction;
-            if ((!_verification.TranscriptConfirmEnabled && !pointer && !requirePrompt)
-                || (m.DeliveryAttempts == 0 && !((pointer || queuedCorrection) && m.LastDeliveryStartedAt != null)))
+            if ((!_verification.TranscriptConfirmEnabled && !pointer && !StandingResumeNote.IsNote(m) && !correction)
+                || (m.DeliveryAttempts == 0 && !((pointer || correction) && m.LastDeliveryStartedAt != null)))
                 continue;
             if (!PromptSubmissionMatch.RequiresTextMatch(m.Body) && !StandingResumeNote.IsNote(m))
                 continue;

+            var userPromptOnly = StandingResumeNote.IsNote(m) || correction && kind != AgentKind.ClaudeCode;
             TranscriptConfirm match;
             if (pointer)
             {
@@ -3505,13 +3496,13 @@ public sealed partial class SessionMessageQueueService
             }
             else if (m.LastDeliveryBaselineSequence is { } floor)
             {
-                match = await TryFindConfirmingRecordAsync(store, sessionId, m.Body, floor, ct, requirePrompt, queuedCorrection);
+                match = await TryFindConfirmingRecordAsync(store, sessionId, m.Body, floor, ct, userPromptOnly);
             }
             else if (m.LastDeliveryStartedAt is { } started)
             {
                 // CARD-0164 null-baseline arm: wall-clock floor from the attempt's own start.
                 match = await TryFindUnobservableConfirmingRecordAsync(
-                    store, sessionId, m.Body, started - tolerance, ct, requirePrompt, queuedCorrection);
+                    store, sessionId, m.Body, started - tolerance, ct, userPromptOnly);
             }
             else
             {
@@ -3857,11 +3848,7 @@ public sealed partial class SessionMessageQueueService
             var reading = await ClassifyTypedComposerAsync(sessionId, sessionKind, [(remaining[0].Id, body)], ct);
             if (ComposerStillHoldsTypedBody(reading.Finding))
             {
-                if (IsCorrection(remaining[0]))
-                {
-                    if (!await CorrectionInComposerAsync(sessionId, sessionKind, body, ct)) return FlushResult.Nothing;
-                }
-                else if (retainOnClear && (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } freshSnapshot
+                if (retainOnClear && (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } freshSnapshot
                     || !ComposerDeliveryEvidence.HeadFragmentIsVisibleWhole(freshSnapshot.RenderedScreen,
                         PtyInputEncoding.NormalizeBody(body.Trim()))))
                     return FlushResult.Nothing;
@@ -3899,12 +3886,6 @@ public sealed partial class SessionMessageQueueService
         return FlushResult.Nothing;
     }

-    private async Task<bool> CorrectionInComposerAsync(Guid sessionId, AgentKind kind, string body, CancellationToken ct) =>
-        kind == AgentKind.ClaudeCode
-        && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot
-        && ClaudeScreen.TryReadComposer(snapshot.RenderedScreen, out var composer)
-        && PromptSubmissionMatch.Normalize(composer) == PromptSubmissionMatch.Normalize(body);
-
     private async Task<FlushResult> EnterOnlyConfirmLockedAsync(
         ISessionMessageQueueStore store,
         Guid sessionId,
@@ -3936,6 +3917,14 @@ public sealed partial class SessionMessageQueueService
         if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } before)
             return FlushResult.Nothing;

+        // A readable box showing unrelated text is a private draft. Use the same paste
+        // evidence as the initial write. Overflow has its own CARD-2742 reading.
+        if (kind == AgentKind.ClaudeCode && ClaudeScreen.TryReadComposer(before.RenderedScreen, out var draft)
+            && (!ComposerDeliveryEvidence.IsVisible("", draft, body)
+                || draft.StartsWith("[Pasted text #", StringComparison.Ordinal) && body.Contains('\n')
+                    && !draft.EndsWith($" +{body.Count(c => c == '\n')} lines]", StringComparison.Ordinal)))
+            return FlushResult.Nothing;
+
         var submitBaseline = await SettlePostEvidenceAsync(sessionId, ct);
         var capturedGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
         var pointerAttempt = PointerFor(kind, head, capturedGeneration);
@@ -3954,7 +3943,7 @@ public sealed partial class SessionMessageQueueService
         try
         {
             await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: await TaskLaunchForAsync(store, head, ct),
-                correction: IsCorrection(head));
+                correction: kind == AgentKind.ClaudeCode && IsCorrection(head));
         }
         catch (Exception ex) when (IsHerdrUnreachable(ex))
         {
@@ -4457,7 +4446,7 @@ public sealed partial class SessionMessageQueueService
         bool overlayRecovery = true, PointerAttempt? pointerAttempt = null, bool resumeNote = false, bool correction = false,
         RunnerTaskLaunch? taskLaunch = null)
     {
-        if (pointerAttempt is not null) overlayRecovery = false;
+        if (pointerAttempt is not null || correction) overlayRecovery = false;
         // Line endings are normalized to LF before anything touches the PTY. Measured against real
         // Claude (probe runs 2026-07-31): a \n in written input is ALWAYS a literal newline in the
         // composer, while a \r MID-body acts as Enter and SUBMITS the fragment before it — and
@@ -4821,8 +4810,8 @@ public sealed partial class SessionMessageQueueService
         DateTime? firstInputDeadlineAt = null, PointerAttempt? pointerAttempt = null, bool resumeNote = false, bool correction = false)
     {
         var strong = PromptSubmissionMatch.RequiresTextMatch(body);
-        var queuedCorrection = correction && kind == AgentKind.ClaudeCode;
         var fullInline = correction || resumeNote || await RequiresCompleteSpecialistPromptAsync(sessionId, body, ct);
+        var userPromptOnly = fullInline && !(correction && kind == AgentKind.ClaudeCode);
         var observable = baseline.Observable;
         var deadline = UtcNow() + TimeSpan.FromSeconds(_verification.TranscriptConfirmTimeoutSeconds);
         if (fullInline && firstInputDeadlineAt is { } inputDeadline && inputDeadline < deadline)
@@ -4866,9 +4855,9 @@ public sealed partial class SessionMessageQueueService
             var match = pointerAttempt is not null
                 ? await ReadPointerReceiptAsync(sessionId, body, pointerAttempt, ct)
                 : observable
-                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, fullInline, queuedCorrection)
+                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, userPromptOnly)
                 : await TryFindUnobservableConfirmingRecordAsync(
-                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, fullInline, queuedCorrection);
+                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, userPromptOnly);
             if (match.Identity)
             {
                 if (!match.Complete)
@@ -5033,13 +5022,8 @@ public sealed partial class SessionMessageQueueService
             // contract only if something else stood in the composer). Observable path keeps today's
             // schedule unconditionally (stale-body recovery needs the re-press even after a redraw).
             var mayReEnter = entersSent < _verification.SubmitAttempts
-                && UtcNow() - lastEnter >= reEnterAfter && (observable || !sawPositiveSubmit);
-            if (mayReEnter && correction)
-            {
-                // A busy Claude can swallow Enter. A redraw or an unrelated draft never authorises another.
-                lastEnter = UtcNow();
-                mayReEnter = queuedCorrection && await CorrectionInComposerAsync(sessionId, AgentKind.ClaudeCode, body, ct);
-            }
+                && UtcNow() - lastEnter >= reEnterAfter
+                && (observable || !sawPositiveSubmit);
             if (mayReEnter)
             {
                 await using var receiptScope = _scopeFactory.CreateAsyncScope();
@@ -5109,22 +5093,20 @@ public sealed partial class SessionMessageQueueService
     /// timestamps are never evidence.
     /// </summary>
     private async Task<TranscriptConfirm> TryFindUnobservableConfirmingRecordAsync(
-        Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct,
-        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
+        Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false)
     {
         await using var scope = _scopeFactory.CreateAsyncScope();
         var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
-        return await TryFindUnobservableConfirmingRecordAsync(store, sessionId, body, confirmFrom, ct, requireCompleteUserPrompt, queuedCorrection);
+        return await TryFindUnobservableConfirmingRecordAsync(store, sessionId, body, confirmFrom, ct, requireCompleteUserPrompt);
     }

     private static async Task<TranscriptConfirm> TryFindUnobservableConfirmingRecordAsync(
-        ISessionMessageQueueStore store, Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct,
-        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
+        ISessionMessageQueueStore store, Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false)
     {
         var fullInline = requireCompleteUserPrompt || await RequiresCompleteSpecialistPromptAsync(store, sessionId, body, ct);
         var channelPrompt = await RequiresSubmittedChannelPromptAsync(store, sessionId, body, ct);
         var candidates = await store.ListUnobservableConfirmCandidatesAsync(
-            sessionId, confirmFrom, (fullInline && !queuedCorrection) || channelPrompt, ct);
+            sessionId, confirmFrom, fullInline || channelPrompt, ct);
         return SelectTranscriptConfirm(body, candidates, fullInline);
     }

@@ -5287,17 +5269,15 @@ public sealed partial class SessionMessageQueueService
     // A fresh scope per poll: this runs outside any caller's DbContext and must see rows the
     // transcript ingestion path is committing from its own scope, concurrently.
     private async Task<TranscriptConfirm> TryFindConfirmingRecordAsync(
-        Guid sessionId, string body, long baselineSequence, CancellationToken ct,
-        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
+        Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false)
     {
         await using var scope = _scopeFactory.CreateAsyncScope();
         var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
-        return await TryFindConfirmingRecordAsync(store, sessionId, body, baselineSequence, ct, requireCompleteUserPrompt, queuedCorrection);
+        return await TryFindConfirmingRecordAsync(store, sessionId, body, baselineSequence, ct, requireCompleteUserPrompt);
     }

     private static async Task<TranscriptConfirm> TryFindConfirmingRecordAsync(
-        ISessionMessageQueueStore store, Guid sessionId, string body, long baselineSequence, CancellationToken ct,
-        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
+        ISessionMessageQueueStore store, Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false)
     {
         var fullInline = requireCompleteUserPrompt || await RequiresCompleteSpecialistPromptAsync(store, sessionId, body, ct);
         var channelPrompt = await RequiresSubmittedChannelPromptAsync(store, sessionId, body, ct);
@@ -5305,18 +5285,20 @@ public sealed partial class SessionMessageQueueService
         // text contains the typed option. CARD-0292's QueueEnqueue/Dequeue/Remove
         // stay excluded — opposite policy, do not copy.
         var candidates = await store.ListConfirmCandidatesAsync(
-            sessionId, baselineSequence, (fullInline && !queuedCorrection) || channelPrompt, ct);
+            sessionId, baselineSequence, fullInline || channelPrompt, ct);
         return SelectTranscriptConfirm(body, candidates, fullInline);
     }

     private static TranscriptConfirm SelectTranscriptConfirm(
         string body, List<TranscriptCandidateRow> candidates, bool fullInline)
     {
+        // Ordinary candidates include Claude's queued_command. A refinement still needs
+        // the entire marked body, and a tool answer can never be its receipt.
+        if (!fullInline && body.StartsWith("[antiphon-task:", StringComparison.Ordinal))
+            fullInline = IsRefinementBody(body);
         var selected = TranscriptConfirm.None;
         foreach (var candidate in candidates)
         {
-            // Claude consumes a correction as queued_command. The broader candidate query
-            // also admits Grok answers, which cannot confirm a complete prompt.
             if (fullInline && candidate.Kind == TranscriptKinds.ToolResult) continue;
             // Keep the first complete match for delivery and diagnostics. Only a complete
             // UserPrompt in this same result set can also substantiate the Check log.
diff --git a/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs b/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
index e3de7fb33d..0f5de05404 100644
--- a/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
+++ b/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
@@ -490,7 +490,8 @@ public sealed partial class SessionMessageQueueStore
         db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId
             && m.Status == QueuedMessageStatus.Sent
             && m.DeliveryVerdict == null
-            && (m.ConversationKey ?? "").StartsWith(RefinementKeyPrefix));
+            && m.ConversationKey != null && (m.ConversationKey.StartsWith(RefinementKeyPrefix)
+                || m.ConversationKey.StartsWith("task-input:") && m.AgentSession.AgentKind == AgentKind.ClaudeCode));

     private IQueryable<SessionQueuedMessage> ComposerlessUnknownAttempts() =>
         db.SessionQueuedMessages.Where(m => m.Status == QueuedMessageStatus.Sent
diff --git a/tests/Antiphon.Server.PhoneHome.Tests/Application/C0682CorrectionTests.cs b/tests/Antiphon.Server.PhoneHome.Tests/Application/C0682CorrectionTests.cs
index f604302c88..9cc06cb3e1 100644
--- a/tests/Antiphon.Server.PhoneHome.Tests/Application/C0682CorrectionTests.cs
+++ b/tests/Antiphon.Server.PhoneHome.Tests/Application/C0682CorrectionTests.cs
@@ -7,6 +7,7 @@ using Antiphon.Server.Domain.Enums;
 using Antiphon.SessionRunner.Contracts;
 using Antiphon.Tests.TestHelpers;
 using Microsoft.EntityFrameworkCore;
+using Microsoft.Extensions.DependencyInjection;
 using Shouldly;
 using TUnit.Core;

@@ -18,6 +19,125 @@ public class C0682CorrectionTests
 {
     private const string Correction = "Stop after the first row.\nKeep its receipt.";

+    [Test]
+    [Arguments("flush")]
+    [Arguments("swallowed")]
+    [Arguments("interrupted")]
+    [Arguments("send-now")]
+    public async Task Collapsed_correction_finishes_the_original_paste_with_enter_only(string recovery)
+    {
+        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
+        using var http = h.Http;
+        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
+        var adapter = h.Bridge.Adapter;
+        var refused = 0;
+        adapter.ConditionalInputWritten = request =>
+        {
+            if (request.Input != "\r")
+                adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(
+                    draft: $"[Pasted text #4 +{adapter.ComposerText.Count(c => c == '\n')} lines]");
+            else if (adapter.ComposerText.Length == 0)
+                adapter.RenderedScreenOverride = null;
+        };
+        if (recovery == "swallowed") adapter.SwallowSubmits = 1;
+        else adapter.BeforeConditionalAdmission = (request, _) =>
+        {
+            if (request.Input == "\r")
+            {
+                refused++;
+                adapter.SnapshotSequence++;
+            }
+            return Task.CompletedTask;
+        };
+        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
+        var row = (await h.RowsAsync()).Single();
+        if (recovery == "swallowed")
+            send.StatusCode.ShouldBe(HttpStatusCode.OK, await send.Content.ReadAsStringAsync());
+        else
+        {
+            send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
+            refused.ShouldBe(3);
+            adapter.BeforeConditionalAdmission = null;
+            adapter.ComposerText.ShouldBe(row.Body);
+            adapter.SubmittedBodies.ShouldBeEmpty();
+            row.Status.ShouldBe(QueuedMessageStatus.Pending);
+            if (recovery == "send-now")
+            {
+                using var retry = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
+                retry.StatusCode.ShouldBe(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
+            }
+            else
+            {
+                if (recovery == "interrupted")
+                {
+                    // A crash after the body write leaves the original claim in Sent.
+                    await using var db = h.Db();
+                    await db.SessionQueuedMessages.Where(m => m.Id == row.Id).ExecuteUpdateAsync(u => u
+                        .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
+                        .SetProperty(m => m.SentAt, row.LastDeliveryStartedAt)
+                        .SetProperty(m => m.DeliveryVerdict, (DeliveryVerdict?)null));
+                    h.QueueClock.Advance(TimeSpan.FromMinutes(10));
+                }
+                await h.Bridge.MarkIdleAsync();
+                await h.Queue.FlushSessionAsync(h.SessionId, default);
+            }
+        }
+        adapter.SubmittedBodies.ShouldBe([row.Body]);
+        adapter.Inputs.Where(i => i != "\r").ShouldBe([Antiphon.Agents.Pty.PtyInputEncoding.WrapIfMultiline(row.Body)]);
+        adapter.Inputs.Count(i => i == "\r").ShouldBe(recovery == "swallowed" ? 2 : 1);
+        var delivered = (await h.RowsAsync()).Single();
+        delivered.Id.ShouldBe(row.Id);
+        delivered.DeliveryAttempts.ShouldBe(1);
+        delivered.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
+    }
+
+    [Test]
+    [Arguments(false)]
+    [Arguments(true)]
+    public async Task Foreign_paste_cannot_authorize_a_correction(bool previousGeneration)
+    {
+        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
+        using var http = h.Http;
+        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
+        var row = await AttemptedAsync(h, http, task, previousGeneration ? 1 : 0, QueuedMessageStatus.Pending, previousGeneration);
+        var adapter = h.Bridge.Adapter;
+        adapter.PrimeComposer("another person's paste");
+        adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(draft: "[Pasted text #7 +35 lines]");
+        using var send = await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/messages/{row.Id}/send-now", new { });
+        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
+        await h.Bridge.MarkIdleAsync();
+        await h.Queue.FlushSessionAsync(h.SessionId, default);
+        adapter.Inputs.ShouldBeEmpty();
+        adapter.ComposerText.ShouldBe("another person's paste");
+        (await h.RowsAsync()).Single().Status.ShouldBe(QueuedMessageStatus.Pending);
+    }
+
+    [Test]
+    public async Task Late_queued_prompt_clears_status_during_the_same_turn_even_after_an_hour()
+    {
+        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
+        using var http = h.Http;
+        var task = await WorkingAsync(h, AgentKind.ClaudeCode);
+        h.Bridge.Adapter.OnSubmitted = body => h.Bridge.InsertTranscriptEntryAsync(TranscriptKinds.QueueEnqueue, body);
+        using var send = await http.PostAsJsonAsync($"/api/agent-tasks/{task}/refine", new { message = Correction, now = true });
+        send.StatusCode.ShouldBe(HttpStatusCode.Conflict);
+        var row = (await h.RowsAsync()).Single();
+        h.QueueClock.Advance(TimeSpan.FromMinutes(65));
+        async Task ObserveAsync(string text)
+        {
+            await h.Runtime.ObserveTranscriptAsync(new(h.SessionId, await h.Bridge.CurrentTranscriptMaxSequenceAsync() + 1,
+                TranscriptKinds.QueuedUserPrompt, Guid.NewGuid().ToString(), null, h.Bridge.Now, "user", text,
+                null, null, null, null, null), default);
+            await h.Bridge.Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(h.SessionId, default);
+        }
+        await ObserveAsync(row.Body[..^10]);
+        (await http.GetStringAsync($"/api/agent-tasks/{task}")).ShouldContain("correction waiting");
+        await ObserveAsync(row.Body);
+        (await http.GetStringAsync($"/api/agent-tasks/{task}")).ShouldNotContain("correction waiting");
+        (await h.RowsAsync()).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
+        h.Bridge.Adapter.SubmittedBodies.ShouldBe([row.Body]);
+    }
+
     [Test]
     [Arguments(AgentKind.ClaudeCode)]
     [Arguments(AgentKind.Codex)]
@@ -208,6 +328,7 @@ public class C0682CorrectionTests
         queued.EnsureSuccessStatusCode();
         await using var db = h.Db();
         var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
+        if (attempts == 0) return row;
         row.Status = status;
         row.DeliveryAttempts = attempts;
         row.LastDeliveryGeneration = h.Bridge.Adapter.AcceptedStartedAt!.Value.AddDays(previousGeneration ? -1 : 0);
diff --git a/tests/derived-impact-index.json b/tests/derived-impact-index.json
index 867ab20c29..b8a7a9976d 100644
--- a/tests/derived-impact-index.json
+++ b/tests/derived-impact-index.json
@@ -9648,20 +9648,21 @@
     },
     {
       "path": "server/Application/Services/SessionRuntimeActionCoordinator.cs",
-      "classes": 39,
+      "classes": 40,
       "reason": "cap",
-      "owed": 14,
+      "owed": 15,
       "first": [
+        "CapacityRecoveryTranscriptTests",
         "ChannelBridgeTests",
         "ChannelInboundRecoveryTests",
         "ChannelOutboundRetentionTests",
         "ChannelPromptCorrelationTests",
         "ChannelReplyDispatcherUnitTests",
         "CodexBootPointerCanaryTests",
-        "CodexCliObservationGapTests",
-        "CompactionRecoveryTests"
+        "CodexCliObservationGapTests"
       ],
       "owedClasses": [
+        "CapacityRecoveryTranscriptTests",
         "ChannelBridgeTests",
         "ChannelInboundRecoveryTests",
         "ChannelOutboundRetentionTests",
@@ -24440,14 +24441,14 @@
       "reason": "cap",
       "owed": 80,
       "first": [
+        "C2742RefundedTypingTests",
         "ChannelPromptCorrelationTests",
         "CompactionRecoveryTests",
         "DispatcherSiblingInspectionSchedulingTests",
         "PendingSettlementDeliveryTests",
         "RepairSourceSettlementTests",
         "SessionGenerationDeliveryOverlapTests",
-        "SessionMessageQueueSupervisionTests",
-        "SessionRunnerEventPumpTests"
+        "SessionMessageQueueSupervisionTests"
       ],
       "owedClasses": [
         "AgentSessionInterruptedLaunchResumeTests",
@@ -24466,10 +24467,10 @@
         "AgentTaskReplyOverlayTests",
         "AgentTaskWorktreeLockOutcomeTests",
         "BootLivenessProbeScopeTests",
-        "C0682CorrectionTests",
         "C0747QueueRowExpiryTests",
         "C0824RefOnlyLandingTests",
         "C2719CallerNoteCollectTests",
+        "C2742RefundedTypingTests",
         "C2742SwallowedEnterTests",
         "C2742UnconfirmedTypingAlarmTests",
         "CapacityObsoleteQueueTests",
@@ -44180,7 +44181,7 @@
         "AgentTaskMidTurnRefineTests",
         "AgentTaskReplyIntegrationTests",
         "AgentTaskStandingAgentDispatchTests",
-        "CapacityRecoveryTranscriptTests",
+        "C0682CorrectionTests",
         "ChannelOutboundRecoveryTests",
         "ChannelReplyDurabilityTests",
         "ChannelReplyLateConfirmDispatchTests",
@@ -63432,8 +63433,8 @@
         "AgentTaskLandReceiptTests",
         "AgentTaskReplyIntegrationTests",
         "ApiErrorRecoveryServiceTests",
+        "C0682CorrectionTests",
         "C2742OverflowRecoveryTests",
-        "C2742RefundedTypingTests",
         "CapacityRecoveryQueueTests",
         "ChannelReplyDurabilityTests",
         "ChannelReplyLateConfirmDispatchTests",
```
