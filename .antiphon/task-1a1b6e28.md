# CARD-0682, Code repair after Review f6bc694b

D1 through D6 have passing Linux witnesses. The branch needs Review and a separate Merge to integrate master. No landing, deployment, restart, mutation or write to a live delegate occurred.

## Source and scope

- Repair owner 1a1b6e28-4e2e-4d5a-8c8b-8546dbdbd65f, original Code and landing owner c60d77e8-f489-47c4-8501-0c5571474798.
- Worktree /work/worktrees/ws-04 on feat/card-task-1a1b6e28. Desktop counterpart C:\Antiphon\worktrees\card-task-1a1b6e28 was not used.
- The full task base is fd92c7accdc7479bb0a57f957c69607c17505aca. The approved work is the CARD-0682 repair brief at .antiphon/inbox/06dde064-cffe-4826-ae09-3ed333380e4c.md and Review f6bc694b-f8e4-40c8-9b45-fd4953add6bc. No separate landed plan, numbered V-n/R-n obligations, or PC-n/variant list was supplied for this repair. The earlier owner's evidence is .antiphon/task-c60d77e8.md. The repair selections are .antiphon/c682/red.md, final.md and phone.md on this runner. The filters and counts below survive workspace retirement.
- Red tests 0d8947d02b8b081ca91116edbab7608446d3420d. Repair 39fc69757b21556e58aee44c912f4980e8dbde0a. Documentation 8da71302bd1afa9d79302611a9976bc958cd71f8. Regenerated impact index and tested source bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a. All changes after this tested commit are report only. See the caller handoff for final publication and merge-tree checks.
- The production patch below is the full zero-context diff of scripts, server and src against the task base. Five server files changed, +139 / -64. The CLI, queue endpoint, request and response DTOs and client remain as on the task base. Documentation covers --now, the existing WhenIdle default, HTTP 409, a typed but unconfirmed row and the same-row recovery path in docs/antiphon-api.md, docs/ops-http.md and .claude/skills/antiphon-delegate/SKILL.md.
- The branch remains a fast-forward from the assigned base. GIT-COMMON and docs/orchestration-loop.md reserve integrating master for the Merge role. Against origin/master 617ce8341e6609f20393e9275a92197bceb09fbb the sole merge-tree conflict was tests/derived-impact-index.json. Regenerate that file from the merged sources. The branch's land-graph-audit --check approved 179 records, digest 1681DE1A1356FBB628DB1C7D66F86809936B961F297935E7413C3EC3E2EDB9AE. No build-definition record changed. A bare update was unnecessary and is reserved for the landing path.
- Restart impact is server. No runner, startup or OS-selected behavior changed. Running source was Linux. GET /api/runner-defaults and /api/session-runners were read. No host was pinned.
- No model, schema or migration change. CP-12 passed 22 model cases, two transcript summary migration invariant cases and two store cases. The migrations downgrade selector did not match.
- All PCs remain pending for caller-commissioned method-scoped SourceLanding Mutation. Zero PC IDs, zero variants, zero red/restore/green cycles, no bound pack or unbound candidate supplied. No mutant evidence is claimed. The ordinary red tests are separate.

## Acceptance

The invariant is one marked row, no second paste of accepted text, and no blind input into another draft or a dialog. Only transcript submission can confirm a correction. I inspected the kind and field shape of stored session 22471786 sequence 115 without displaying its text. It is QueuedUserPrompt with role user, timestamp, UUID, parent UUID and a text field. The fake writes this shape without a synthetic turn end. The morning's exact production refusal remains unproved. Tests force stale output deterministically.

| Finding | Red witness and final result |
|---|---|
| D1 | CP-1 working Claude returned 409 and both late-read cases missed LateConfirmed before repair. All three passed after repair. A complete Claude queued record beyond the attempt floor confirms the correction. QueueEnqueue alone stays unconfirmed. The same and relaunched generations both release the next queued row once. CP-6 passed 127 tests including queued late-confirm without retyping, enqueue exclusion and truncated prompt parking. |
| D2 | CP-1 crash, pre-body Herdr refusal and absent composer echo all failed before repair. All three passed. A known pre-byte refusal restores the old values. An unsubmitted attempt keeps its evidence in Pending. An interrupted claim can resume after catch-up and the normal age and clear-box gates. A private draft remains untouched. CP-2 and CP-5 cover interrupted attempts, refund, dialog, overflow and bounded fallback. The existing interrupted-attempt discovery window still applies, so a crash first revisited outside that window has no new automatic recovery guarantee. |
| D3 | CP-1 parked and prior-generation rows both returned 409 before repair. Both now deliver once on their existing IDs after the receipt check and clear composer gate. A draft or unreadable composer still holds even after a generation change. |
| D4 | CP-1 late read failed and CP-2 Codex Enter-only recovery returned a null receipt despite a stored delivery. Both passed. Reconciliation returns a transcript receipt on Delivered or LateConfirmed. A fresh request against an already nonpending row still gets 409. |
| D5 | CP-1 redraw, continuous stale output and swallowed Enter failed before repair. All passed. Up to three conditional writes per correction body or Enter can refresh stale output. A changed epoch, input revision, dialog or draft vetoes the retry. A swallowed Enter is eligible for a bounded re-press only with the matching Claude composer. CP-5 and CP-18 cover CARD-2742. The pre-existing non-correction retry behavior is preserved. |
| D6 | CP-3 lost the 17-minute wait on a typed Sent row. The check and status case passed after repair and the wait clears on confirmation. CP-11 verified the existing settlement notice. |

Other checks passed for the CLI, check projection, spills, dialogs, the isolated Codex boot pointer canary and all portable explicit impact rows. The eight matched kinds were codex-real-cli-boot, e2e-unknown-input-hold, input-delivery-uncertainty, layering-guard, persistence-model-checks, server-git-start-sites, test-fixture-cleanup and test-lane-category. CP-9 and CP-30 cover the six policy classes and the mechanical, platform and layering guards, 87 cases in those nine Antiphon.Tests classes. CP-19 through CP-30 cover the 12 repository invariant filters, 808 passed. No complete assembly or Unit lane was selected. The derived reader expansion is bounded separately from the explicit globs. Capped paths and additional reader counts were the delegate skill 196, ops-http 195, AgentSessionRuntime 143, AgentTaskReplyService 49, SessionMessageQueueService 130 and AgentTaskReplyStore 7. Those counts overlap. The release backstop owns the wider expansion.

Windows remains outstanding. The repair selector names AgentSessionServiceIntegrationTests, GrokDelegateEndToEndTests, SessionMessageQueueGrokPtyIntegrationTests, SessionMessageQueuePtyIntegrationTests, SessionQueueReceiptPlumbingTests and Antiphon.E2E AgentTaskLandDeliveryE2ETests.C488_ReviewDeliveryCrashMatrix_Batch4*. CP-17 passed 41 and skipped nine CodexComposerContractTests(real) variants on Linux. The earlier owner also recorded Card1277PtyHostFixtureTests, headed explicit CodexBootWedgeProbeTests, 12 CodexContractTests(real) variants and DelegationReportFormatterTests.reported_repository_paths_normalize_relative_and_absolute_windows_forms. No native pass is inferred. The prior owner's 53m30s first batch had 3,854 passes, seven failures and 13 skips. Their targeted rerun had 137 passes, six C2531HeldSyncDebtTests failures and 12 skips. That prior observer comparison evidence is unchanged. The repair did not integrate the separate master fix or test C2531.

## Verification and cost

The red group executed 22 cases, eight passed and 14 failed at the intended assertions. The initial Final group executed 1,802 cases with 1,802 passes and nine further skips. It exited 3 because I omitted PhoneHomeQueuedTurnTests and PhoneHomeStrandedQueueTests from CP-4. The two selected classes passed 21 cases against a minimum of 45. A corrected filter kept the minimum, included those classes and passed 55 cases. Only that corrected CP-4 counts toward the accepted total of 1836 passed, zero failed, 9 skipped. The earlier roster miss remains recorded. Two red plan syntax rejections (build label missing, then reused across projects) and a Final wildcard syntax refusal executed zero tests. No timeouts or assertions changed. No repeated run for load or for a flake.

Every CHECKPOINT line below is verbatim. The row and build provenance, full SHA at start and end, clean tracked status, worktree, actual test method and class names, result counts and nonzero execution were checked in the reports and fresh TRX. All slots were granted. The checkpoint tool acquires its own build and test leases. Additional gated drivers were scripts/antiphon regenerate-derived-impact-index (slot=granted waited=22s, held 43s) and the prerequisite client npm ci and npm run build for E2E (slot=granted waited=0s, held 103s). The land-graph audit is a graph inspection with two MSBuild evaluation passes. The CLI bootstrapped its own missing tools. No unlisted test driver or second checkout build. Outside writers to owned workspace or output paths are unsupported.

**R1 follow-up for the orchestrator.** Commission Debug on the whole 30-row selection 20261226-093616-131a at bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a. Exact selection in the CHECKPOINT lines and .antiphon/checkpoints/20261226-093616-131a/manifest.resolved.yaml. Debian GNU/Linux 12, 24 cores, reported load averages 56.55 / 44.96 / 36.07 at 10:06:42 UTC. Total wall 1,849.315 s, execution 1,787.592 s, admission-only 61.723 s, 19 builds one at a time, two concurrent rows, sequential equivalent 49m19s. CP-9 wall 243.9 s, CP-30 241.8 s, CP-17 220.9 s with 84 s slot wait, CP-6 213.5 s, CP-1 211.8 s. No row took 30 minutes. Identify shared host setup cost and contention before another broad run. No subdelegation from Code.

### R11

1. The changed cases themselves start zero shell, Git, CLI or real PTY children in setup, execution and teardown. They use in-process HTTP, simulated conditional writes, a fake clock or advancing queue clock, and isolated database fixtures. Shared PostgreSQL startup belongs to the test host. The pre-existing real CLI canary runs separately. There is no per-start Windows multiplier for the new cases and no separate design budget.
2. PostgreSQL schema images are shared. Each HTTP case still constructs an isolated host, runtime, adapter, session and schema in the existing PhoneHomeOutageHarness. This is a cost to investigate under R1. CP-1 measured 186.27 s test wall for 20 cases. Database, per-host and external-call breakdowns unavailable in the group report are unknown.
3. The attempt fixture seeds the actual marked queue row through refine and stamps the pre-crash state directly. No CLI history is replayed.
4. One multiline correction exposes separate body and Enter. A second row proves queue progress. The relaunch variant moves one generation. One unrelated draft and the original reply negative control protect attribution.
5. Queue time advances ten minutes for crash and catch-up, 17 minutes for the waiting display. Conditional admission and submission hooks replace sleeps. Production polling still runs on the advancing clock.
6. Assertions examine HTTP results, row ID, verdict and attempt evidence, terminal input and submitted bodies, queue progression and waiting text. The CLI contract is isolated in its original project.
7. A repeated read in these cases follows a change in attempt state, transcript, generation, draft or queue. The delivery receipt uses the tracked verdict. Re-observation follows stale conditional input and checks the same epoch and revision.
8. The indexed queue prefix filter includes Sent with a null verdict. Refinement event IDs are matched against the filtered rows. There is no nested full-transcript walk added per case. The late check pulls once for a batch with attempted Claude corrections.
9. MessageQueue fixture serialization is retained. Independent projects can overlap under the scheduler. PTY test rows are exclusive.
10. No new child processes or limiter are introduced. Existing real-process projects retain their own limits.
11. Three red builds and 19 Final builds used native output. The one corrected row had a separate checkpoint producer at the same SHA. Within the group the same project shares its verified build.
12. Each exact class or method filter was checked against the TRX. The expanded class counts below include skipped variants. Corrected CP-4 executed 13 immediate, eight outage, 18 queued-turn and 16 stranded cases.

## Source-bound checkpoints

### 20261226-091921-4d21

Source 0d8947d02b8b081ca91116edbab7608446d3420d. Evidence /work/worktrees/ws-04/.antiphon/checkpoints/20261226-091921-4d21/report.md.

| Native build | Project | Seconds | Slot | Wait seconds |
|---|---|---:|---|---:|
| bin-c682 | tests/Antiphon.Server.PhoneHome.Tests | 108.4 | granted | 0 |
| bin-c682q | tests/Antiphon.Server.SessionQueue.Tests | 25.2 | granted | 0 |
| bin-c682s | tests/Antiphon.Tests | 208 | granted | 9 |

| Row | State | Run seconds | Classes with TRX counts |
|---|---|---:|---|
| CP-1 | red | 243.7 | C0682CorrectionTests 20 |
| CP-2 | red | 32.7 | SessionMessageQueueCodexPointerTests 1 |
| CP-3 | red | 61.6 | AgentTaskCheckSweepTests 1 |

```text
CHECKPOINT CP-2 commit=0d8947d02b8b081ca91116edbab7608446d3420d build=ok filter=/*/*/SessionMessageQueueCodexPointerTests/C0682_Send_now_returns_the_receipt_after_pointer_recovery executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-091921-4d21/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=0d8947d02b8b081ca91116edbab7608446d3420d sourceState=clean buildSource=verified sourceMode=head
PHASES CP-2 slotWait=0s build=25.1553663s startup=10.5169277s testsWall=11.7139744s teardown=7.2224829s hostWall=29.4533848s
CHECKPOINT CP-1 commit=0d8947d02b8b081ca91116edbab7608446d3420d build=ok filter=/*/*/C0682CorrectionTests/* executed=20 passed=8 failed=12 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-091921-4d21/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=0d8947d02b8b081ca91116edbab7608446d3420d sourceState=clean buildSource=verified sourceMode=head
PHASES CP-1 slotWait=0s build=108.4222858s startup=3.9883622s testsWall=221.3047851s teardown=10.0206329s hostWall=235.31378s
CHECKPOINT CP-3 commit=0d8947d02b8b081ca91116edbab7608446d3420d build=ok filter=/*/*/AgentTaskCheckSweepTests/C0682_Check_and_status_name_only_the_oldest_unread_correction executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-091921-4d21/rows/CP-3/run.trx slot=granted waited=0s dirty=0 source=0d8947d02b8b081ca91116edbab7608446d3420d sourceState=clean buildSource=verified sourceMode=head
PHASES CP-3 slotWait=9s build=208.0198471s startup=32.9714754s testsWall=20.0884437s teardown=3.8010055s hostWall=56.8609246s
BUDGET wall=425.311s execution=425.311s admissionOnly=0.000s
```

### 20261226-093616-131a

Source bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a. Evidence /work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/report.md.

| Native build | Project | Seconds | Slot | Wait seconds |
|---|---|---:|---|---:|
| bin-c682-1 | tests/Antiphon.Server.PhoneHome.Tests | 76.9 | granted | 0 |
| bin-c682-2 | tests/Antiphon.Server.SessionQueue.Tests | 25.8 | granted | 0 |
| bin-c682-3 | tests/Antiphon.Tests | 141.5 | granted | 0 |
| bin-c682-12 | tests/Antiphon.Server.Persistence.Tests | 16 | granted | 21 |
| bin-c682-13 | tests/Antiphon.Server.Hosting.Tests | 23.7 | granted | 45 |
| bin-c682-14 | tests/Antiphon.Server.Attention.Tests | 32.1 | granted | 121 |
| bin-c682-15 | tests/Antiphon.Server.Git.Tests | 16 | granted | 96 |
| bin-c682-16 | tests/Antiphon.Tests.Scripts | 32.2 | granted | 51 |
| bin-c682-17 | tests/Antiphon.Agents.Codex.Tests | 22.5 | granted | 76 |
| bin-c682-18 | tests/Antiphon.Agents.Pty.Tests | 25.9 | granted | 109 |
| bin-c682-20 | tests/Antiphon.E2E | 42.1 | granted | 21 |
| bin-c682-21 | tests/Antiphon.GitInProcess.Tests | 18 | granted | 0 |
| bin-c682-22 | tests/Antiphon.MarkdownPdf.Tests | 8.8 | granted | 0 |
| bin-c682-23 | tests/Antiphon.Messaging.Tests | 43.3 | granted | 36 |
| bin-c682-24 | tests/Antiphon.PtyHost.Tests | 22.5 | granted | 63 |
| bin-c682-25 | tests/Antiphon.Resilience.Tests | 22.7 | granted | 70 |
| bin-c682-27 | tests/Antiphon.SessionRunner.Tests | 31.8 | granted | 46 |
| bin-c682-28 | tests/Antiphon.Tests.AssemblyCensus | 55.6 | granted | 0 |
| bin-c682-29 | tests/Antiphon.Tests.Invariants | 15.7 | granted | 0 |

| Row | State | Run seconds | Classes with TRX counts |
|---|---|---:|---|
| CP-1 | green | 211.8 | C0682CorrectionTests 20 |
| CP-2 | green | 107.5 | SessionMessageQueueCodexPointerTests 29, SessionMessageQueueInterruptedAttemptTests 25, SessionMessageQueueUnreadableDialogTests 7 |
| CP-3 | green | 172.4 | ClaudeDialogDeliveryTests 2, AgentTaskInputFallbackTests 13, AgentTaskInputSpillTests 15, AgentTaskMidTurnRefineTests 39, AgentTaskRefineTests 9, AgentTaskCheckSweepTests 39 |
| CP-4 | roster-miss | 147.3 | PhoneHomeImmediateSendTests 13, PhoneHomeOutageMentionTests 8 |
| CP-5 | green | 149.7 | C2742OverflowRecoveryTests 6, C2742RefundedTypingTests 4, C2742SwallowedEnterTests 4, C2742UnconfirmedTypingAlarmTests 5, SessionMessageQueuePhoneHomeDropTests 5, SessionMessageQueueWedgedHeadTests 62 |
| CP-6 | green | 213.5 | SessionMessageQueueDeliveryVerificationTests 127 |
| CP-7 | green | 123 | AgentSessionRuntimeBoundedReadTests 18, AgentSessionRuntimeTests 63, AgentTaskCheckServiceUnitTests 2 |
| CP-8 | green | 178.7 | LandRefusalDeliveryWitnessTests 24, CodexCliObservationGapTests 10, GrokRulesReadyOrderingTests 5, GrokRulesCompactionRecoveryTests 11, StandingSessionSwitchConcurrencyTests 31 |
| CP-9 | green | 243.9 | SlowTestTripwireTests 2, ServerGitProcessTests 23, SlowTestRegistryMergeTests 5, DerivedImpactIndexTests 26, TestClassificationPolicyTests 45 |
| CP-10 | green | 162.3 | CodexBootPointerCanaryTests 1 |
| CP-11 | green | 75.2 | AgentTaskReplyIntegrationTests 1 |
| CP-12 | green | 68.5 | Phase9AgentTaskReplyStoreTests 2, AppDbContextModelTests 22, SessionTranscriptSummaryMigrationInvariantTests 2 |
| CP-13 | green | 82.7 | SessionQueueAbandonTests 22 |
| CP-14 | green | 88.9 | AttentionServiceTests 173 |
| CP-15 | green | 86.6 | GitIndexLockTests 11 |
| CP-16 | green | 80.5 | DelegateCommandTests 15 |
| CP-17 | green | 220.9 | CodexStartupReadinessTests 32, CodexComposerContractTests 18 |
| CP-18 | green | 5 | C2742OverflowedComposerTests 7 |
| CP-19 | green | 26 | ConPtyEnvironmentIsolationGuardTests 6, ProcessSpawnLimitInvariantTests 1, TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3, LiveClaudeExecutableWiringInvariantTests 1, LiveClaudeEvidenceWiringInvariantTests 3, LiveClaudeInventoryTests 1 |
| CP-20 | green | 6.2 | TestClassificationGuardTests 1, AntiphonAppFixtureHostPathInvariantTests 1 |
| CP-21 | green | 22.6 | GitInProcessAssemblyTests 3 |
| CP-22 | green | 5.2 | FakeBrowserSolutionInvariantTests 1 |
| CP-23 | green | 5.2 | PublishWorkflowSanityTests 2, TestClassificationGuardTests 1 |
| CP-24 | green | 8.4 | TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3 |
| CP-25 | green | 33.7 | ResilienceAssemblyTests 2 |
| CP-26 | green | 14.1 | ServerGitAssemblyTests 3 |
| CP-27 | green | 11.3 | C0824WorkspaceSlotTimeoutBudgetTests 82, PtyHostDeploymentGuardTests 3, WindowsShellGuardAuditTests 3, NativeLinuxPolicyWitnessTests 3, TestClassificationGuardTests 1 |
| CP-28 | green | 53.3 | CensusAssembliesTests 3, CheckpointAssemblyGuardTests 5, CheckpointLaneCensusTests 3, RepositoryInvariantRosterTests 3, LiveClaudeCoreRosterTests 1, HistoricalCheckpointCaseSelectionTests 1 |
| CP-29 | green | 113.6 | AgentContextContractTests 10, AntiphonTestsProjectReferenceGuardTests 7, AppHostBrokerSourceGuardTests 2, AdditiveMigrationRuleWitnessTests 8, BootstrapCheckInvariantTests 1, BlockedTaskParkProjectionTests 2, Card1451PlanFoldTests 4, CheckpointToolProjectContractTests 11, CheckpointTaskScriptInvariantTests 1, BuildSlotClientClockGuardTests 12, CardFilePrivacyDocumentationTests 1, CodexBoundaryGuardTests 5, CodexRunnerBoundaryGuardTests 5, CustodyHelperContractTests 11, CheckpointRepeatDocumentationTests 1, DelegationAllowedRootsFileTests 1, CommitOnSettleDocumentationTests 2, DelegationHarnessCensusTests 7, DirectoryBuildRspTests 2, DispatchBaseWarningRosterTests 11, DistillerCommandInvariantTests 1, DockerDeliveryObservationInvariantTests 1, DockerStackDocumentationTests 22, DotnetToolManifestContractTests 2, E2EArtifactPathGuardTests 6, E2ECopyOwnedPtyHostAppHostContractTests 1, CardFileRepositoryTryKillTests 1, EvidencePolicyWorkflowTests 4, Grok47RoutingNameCensusTests 1, HerdrBoundaryGuardTests 4, HerdrRunnerBoundaryGuardTests 5, HostedPumpCancellationGuardTests 10, KeepSixCommandInvariantTests 1, KeepSixDocumentationTests 3, MergeArtifactGuardTests 2, LandGraphAuditProjectInstanceTests 1, OrchestratorInstructionsGuidanceTests 6, LinkedTestHelperClosureTests 3, PackageVersionPinContractTests 2, MidTurnInterruptDocumentationTests 1, OsWitnessCheckInvariantTests 1, PipelineHandoffRouteDocumentationTests 4, PipelineDefinitionDocumentationTests 1, PlanCoverageBindingInvariantTests 3, PerTaskFinalUnitLaneWitnessTests 1, PostgresSnapshotJobInvariantTests 1, ProviderEndpointProjectionInvariantTests 2, PostgresPoolConfigurationTests 1, PtyHostReaperInvariantTests 1, PublishedRoutingDocumentationTests 9, ReleaseBranchModelDocumentationTests 5, RepairSourceDocumentationTests 3, RepositoryChildRecoveryCommandInvariantTests 1, ReviewTestQualityChecklistWitnessTests 4, LinuxOnlyExpectedSkipClosureTests 1, RunnerDrainScriptInvariantTests 1, RunnerPushCredentialDocsTests 1, RunnerReadSourcePinTests 1, RunnerSlotsCommandInvariantTests 1, SeedSmokeTargetingPackContractTests 4, Server2PostgresDeployInvariantTests 1, ServerRepositoryMirrorsInvariantTests 1, SessionRunnerGrokLineEndingContractTests 1, StableBuildOutputDocumentationTests 39, StandingPipelinePolicyDocumentationTests 12, TestDataPruneCommandInvariantTests 1, WatchedTestRunInvariantTests 1, WhyMissedWriteUpContractTests 1, PostgresConnectionPolicyGuardTests 6, RcProjectCategoryCatalogTests 1, RepositoryMutationLeaseInvariantTests 1, SelectorLineEndingAttributeTests 1, ShellFixtureLineEndingContractTests 2, TestProjectSolutionMembershipTests 3, TrackedPathCaseCollisionInvariantTests 2, ProcessSpawnTimeoutPolicyTests 2, TestFixtureCleanupGuardTests 1, ExpectedPlatformSkipClosureTests 1 |
| CP-30 | green | 241.8 | BuildOutputNestingTests 18, AreaMapContractTests 6, AwayDigestSendInvariantTests 1, BootStallDocumentationTests 5, PhoneHomeCompletedCardTransportInvariantTests 1, C0824TransportLimiterTests 10, CheckpointManifestDocumentationTests 10, D2AdvisoryDocumentationTests 7, CodexRootExecContractInvariantTests 2, EfLambdaClockGuardTests 12, ExpectedDurationSyncTests 7, ChannelOutboundContractTests 2, ExpectedPlatformSkipRosterInvariantTests 10, C1514LandingSplitBudgetTests 5, GitRepositoryProbeBoundaryTests 6, DerivedImpactIndexInvariantTests 3, NativeLinuxPolicyWitnessTests 3, C1729LayeringGuardTests 13, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, GrokRunnerImageContractTests 26, LandDeliveryWaitRoutingTests 4, MechanicalPcContractTests 11, LiveLaneExecutableInvariantTests 4, NativeWindowsFixtureGateTests 5, OrchestratorBundleOwnershipTests 11, PostLandMutationContractTests 30, PostLandRetrospectiveContractTests 4, PostgresSnapshotInvariantTests 2, RegisterPostgresSnapshotInvariantTests 1, ProviderEndpointDocumentationTests 3, RunnerBranchContractDocumentationTests 11, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, RollingProductionMountInvariantTests 2, RcRosterRepairTests 3, ScriptModelSpawnLaneTests 36, RcCoverageAdmissionTests 1, PlanCheckpointClassSelectionGuardTests 4, NativeLinuxPolicyWitnessMutationTests 12, SequentialOverrideWordingTests 4, Server2PostgresComposeInvariantTests 11, SiblingInspectionDeadlineWitnessTests 1, TaskPlatformGuidanceTests 5, StandingBootDocumentationTests 3, TestLaneCategoryGuardTests 2, WindowsUnitPlatformAdmissionInvariantTests 5, TestClassificationGuardTests 1, SessionRunnerAbsenceEvidenceDocumentationTests 1, LiveLaneInventoryInvariantTests 3, LiveLaneGateScanInvariantTests 2, LiveLaneFingerprintInvariantTests 1, LandNonCodeSkipInvariantTests 1, IncrementalSelectionSoundnessInvariantTests 2, RetiredTempContainerHostInvariantTests 1, TestDbFixtureLazyInitializationInvariantTests 1, VolumeRetirementPublicationInvariantTests 1, ExpectationWatchdogJobInvariantTests 1, LiveLaneIsolationInvariantTests 2 |

```text
CHECKPOINT CP-4 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(PhoneHomeImmediateSendTests*)|(PhoneHomeOutageMentionTests*)/* executed=21 passed=21 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-4 slotWait=0s build=76.8997729s startup=17.5030137s testsWall=115.3980598s teardown=3.2058673s hostWall=136.106941s
CHECKPOINT CP-1 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(C0682CorrectionTests*)/* executed=20 passed=20 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-1 slotWait=0s build=0s startup=4.3635901s testsWall=186.272975s teardown=10.273745s hostWall=200.9103095s
CHECKPOINT CP-2 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(SessionMessageQueueCodexPointerTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueueUnreadableDialogTests*)/* executed=61 passed=61 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-2/run.trx slot=granted waited=23s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-2 slotWait=23s build=25.784583s startup=10.0450274s testsWall=60.6983384s teardown=8.431124s hostWall=79.1744899s
CHECKPOINT CP-3 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(AgentTaskCheckSweepTests*)|(AgentTaskRefineTests*)|(AgentTaskMidTurnRefineTests*)|(AgentTaskInputSpillTests*)|(AgentTaskInputFallbackTests*)|(ClaudeDialogDeliveryTests*)/* executed=117 passed=117 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-3/run.trx slot=granted waited=43s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-3 slotWait=43s build=141.4981594s startup=22.7012024s testsWall=97.3500633s teardown=4.6213408s hostWall=124.6726062s
CHECKPOINT CP-5 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(C2742SwallowedEnterTests*)|(C2742RefundedTypingTests*)|(C2742UnconfirmedTypingAlarmTests*)|(C2742OverflowRecoveryTests*)|(SessionMessageQueuePhoneHomeDropTests*)|(SessionMessageQueueWedgedHeadTests*)/* executed=86 passed=86 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-5/run.trx slot=granted waited=22s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-5 slotWait=22s build=0s startup=13.4496228s testsWall=104.7572184s teardown=4.9616955s hostWall=123.1685367s
CHECKPOINT CP-7 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(AgentSessionRuntimeTests*)|(AgentSessionRuntimeBoundedReadTests*)|(AgentTaskCheckServiceUnitTests*)/* executed=83 passed=83 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-7/run.trx slot=granted waited=32s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-7 slotWait=32s build=0s startup=26.3187742s testsWall=26.0007206s teardown=35.5287967s hostWall=87.8482914s
CHECKPOINT CP-6 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(SessionMessageQueueDeliveryVerificationTests*)/* executed=127 passed=127 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-6/run.trx slot=granted waited=50s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-6 slotWait=50s build=0s startup=19.1118354s testsWall=122.7650658s teardown=15.9459641s hostWall=157.8228652s
CHECKPOINT CP-8 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(CodexCliObservationGapTests*)/* executed=81 passed=81 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-8/run.trx slot=granted waited=21s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-8 slotWait=21s build=0s startup=14.4507124s testsWall=122.3918694s teardown=11.8005307s hostWall=148.6431124s
CHECKPOINT CP-9 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(ServerGitProcessTests*)|(DerivedImpactIndexTests*)|(TestClassificationPolicyTests*)|(SlowTestTripwireTests*)|(SlowTestRegistryMergeTests*)/* executed=101 passed=101 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-9/run.trx slot=granted waited=46s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-9 slotWait=46s build=0s startup=10.6229766s testsWall=181.7360028s teardown=0.415672s hostWall=192.774651s
CHECKPOINT CP-10 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/(CodexBootPointerCanaryTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-10/run.trx slot=granted waited=104s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-10 slotWait=104s build=0s startup=27.2384447s testsWall=17.1932198s teardown=8.3233533s hostWall=52.7550176s
CHECKPOINT CP-11 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*/AgentTaskReplyIntegrationTests/C2719_settling_with_an_unread_refinement_says_so_in_the_completion executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-11/run.trx slot=granted waited=29s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-11 slotWait=29s build=0s startup=19.6518023s testsWall=14.7541357s teardown=6.8613168s hostWall=41.2672548s
CHECKPOINT CP-12 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)|(Phase9AgentTaskReplyStoreTests*)/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-12/run.trx slot=granted waited=27s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-12 slotWait=48s build=15.9696528s startup=21.5091286s testsWall=12.5786607s teardown=3.1545307s hostWall=37.2423197s
CHECKPOINT CP-13 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-13/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-13 slotWait=45s build=23.6607908s startup=4.1599699s testsWall=61.5426018s teardown=11.4432192s hostWall=77.1457907s
CHECKPOINT CP-14 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-14/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-14 slotWait=121s build=32.1198898s startup=14.342527s testsWall=60.6927607s teardown=8.349079s hostWall=83.3843666s
CHECKPOINT CP-15 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(GitIndexLockTests*)/* executed=11 passed=11 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-15/run.trx slot=granted waited=58s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-15 slotWait=154s build=16.0469771s startup=2.1092274s testsWall=0.0125786s teardown=0.4450512s hostWall=2.5668571s
CHECKPOINT CP-16 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(DelegateCommandTests*)/* executed=15 passed=15 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-16/run.trx slot=granted waited=70s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-16 slotWait=121s build=32.2386209s startup=4.2033429s testsWall=0.2390313s teardown=0.5562198s hostWall=4.9985939s
CHECKPOINT CP-17 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(CodexComposerContractTests*)|(CodexStartupReadinessTests*)/* executed=41 passed=41 failed=0 skipped=9 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-17/run.trx slot=granted waited=84s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-17 slotWait=160s build=22.473986s startup=4.3498174s testsWall=126.4675324s teardown=0.2242704s hostWall=131.0416198s
CHECKPOINT CP-18 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(C2742OverflowedComposerTests*)/* executed=7 passed=7 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-18/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-18 slotWait=109s build=25.929884s startup=1.8950368s testsWall=0.0383258s teardown=0.2684671s hostWall=2.2018298s
CHECKPOINT CP-19 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-19/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-19 slotWait=0s build=0s startup=5.298032s testsWall=14.5001954s teardown=0.4914817s hostWall=20.289709s
CHECKPOINT CP-20 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-20/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-20 slotWait=21s build=42.0528194s startup=1.8610542s testsWall=0.1247303s teardown=0.2960009s hostWall=2.2817851s
CHECKPOINT CP-22 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-22/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-22 slotWait=0s build=8.8281705s startup=2.0387959s testsWall=0.0196546s teardown=0.2683636s hostWall=2.3268139s
CHECKPOINT CP-23 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-23/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-23 slotWait=36s build=43.2784613s startup=1.9924813s testsWall=0.0459324s teardown=0.3721497s hostWall=2.4105632s
CHECKPOINT CP-21 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-21/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-21 slotWait=0s build=17.9534643s startup=1.9496968s testsWall=14.5603858s teardown=0.3505463s hostWall=16.8606287s
CHECKPOINT CP-24 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-24/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-24 slotWait=63s build=22.4563674s startup=3.1974375s testsWall=0.5551752s teardown=0.4527165s hostWall=4.2053291s
CHECKPOINT CP-26 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-26/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-26 slotWait=0s build=0s startup=3.5555832s testsWall=3.1374337s teardown=0.2417247s hostWall=6.9347412s
CHECKPOINT CP-27 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=92 passed=92 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-27/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-27 slotWait=46s build=31.7827102s startup=4.8338917s testsWall=1.7245138s teardown=0.835736s hostWall=7.3941418s
CHECKPOINT CP-25 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-25/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-25 slotWait=70s build=22.7071322s startup=4.3847478s testsWall=22.0709544s teardown=0.6689759s hostWall=27.1246778s
CHECKPOINT CP-28 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-28/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-28 slotWait=0s build=55.6165031s startup=4.6728267s testsWall=44.4852346s teardown=0.6167191s hostWall=49.7747803s
CHECKPOINT CP-29 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*.Invariants/*/* executed=304 passed=304 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-29/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-29 slotWait=0s build=15.7063211s startup=2.1547709s testsWall=105.4873326s teardown=1.1708888s hostWall=108.8129921s
CHECKPOINT CP-30 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=reused filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-093616-131a/rows/CP-30/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-30 slotWait=0s build=0s startup=8.5483553s testsWall=228.4047782s teardown=0.9598461s hostWall=237.9129795s
BUDGET wall=1849.315s execution=1787.592s admissionOnly=61.723s
```

### 20261226-100721-92f2

Source bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a. Evidence /work/worktrees/ws-04/.antiphon/checkpoints/20261226-100721-92f2/report.md.

| Native build | Project | Seconds | Slot | Wait seconds |
|---|---|---:|---|---:|
| bin-c682-1 | tests/Antiphon.Server.PhoneHome.Tests | 17 | granted | 0 |

| Row | State | Run seconds | Classes with TRX counts |
|---|---|---:|---|
| CP-4 | green | 173.3 | PhoneHomeImmediateSendTests 13, PhoneHomeOutageMentionTests 8, PhoneHomeQueuedTurnTests 18, PhoneHomeStrandedQueueTests 16 |

```text
CHECKPOINT CP-4 commit=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a build=ok filter=/*/*/(PhoneHomeImmediateSendTests*)|(PhoneHomeOutageMentionTests*)|(PhoneHomeQueuedTurnTests*)|(PhoneHomeStrandedQueueTests*)/* executed=55 passed=55 failed=0 skipped=0 trx=/work/worktrees/ws-04/.antiphon/checkpoints/20261226-100721-92f2/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a sourceState=clean buildSource=verified sourceMode=head
PHASES CP-4 slotWait=0s build=16.983557s startup=12.3033129s testsWall=142.8858239s teardown=14.0022781s hostWall=169.1914143s
BUDGET wall=195.237s execution=195.237s admissionOnly=0.000s
```


## Production diff

Generated with git diff --no-color --unified=0 fd92c7accdc7479bb0a57f957c69607c17505aca..bffcda4ed3f8f7d46fabc7c9bdba2fb9e4d5e65a -- server/ src/ scripts/.

```diff
diff --git a/server/Application/Interfaces/IAgentTaskReplyStore.cs b/server/Application/Interfaces/IAgentTaskReplyStore.cs
index b90b1b7938..f26ab43f5f 100644
--- a/server/Application/Interfaces/IAgentTaskReplyStore.cs
+++ b/server/Application/Interfaces/IAgentTaskReplyStore.cs
@@ -181 +181 @@ public interface IAgentTaskReplyStore
-    Task<List<SessionQueuedMessage>> ListPendingByKeyPrefixAsync(Guid sessionId, string first, string second, CancellationToken ct);
+    Task<List<SessionQueuedMessage>> ListUnconfirmedByKeyPrefixAsync(Guid sessionId, string first, string second, CancellationToken ct);
diff --git a/server/Application/Services/AgentSessionRuntime.cs b/server/Application/Services/AgentSessionRuntime.cs
index 70340fbea4..6fb02c39e4 100644
--- a/server/Application/Services/AgentSessionRuntime.cs
+++ b/server/Application/Services/AgentSessionRuntime.cs
@@ -3,0 +4 @@ using System.Text;
+using Antiphon.Agents.Pty;
@@ -2342 +2343,2 @@ public sealed partial class AgentSessionRuntime
-        Guid sessionId, string input, CancellationToken ct, bool trackManualTurn = true, RunnerTaskLaunch? taskLaunch = null)
+        Guid sessionId, string input, CancellationToken ct, bool trackManualTurn = true, RunnerTaskLaunch? taskLaunch = null,
+        bool correction = false)
@@ -2353,6 +2355,26 @@ public sealed partial class AgentSessionRuntime
-        var observation = await ObserveDialogAsync(sessionId, ct);
-        var request = ProviderDialogObservationService.Request(observation, sessionId,
-            SessionGeneration.Normalize(session.StartedAt), input) with { TaskLaunch = taskLaunch };
-        ProviderDialogObservationService.RequireWritten(await WriteConditionalAsync(sessionId, request, ct));
-        var submitted = RecordTerminalInput(sessionId, input);
-        if (submitted && trackManualTurn) TryStartManualTurnTracking(sessionId, observation!.OutputSequence);
+        // A busy Claude redraw can invalidate a snapshot before the conditional write. Only
+        // stale-observation guarantees zero bytes and permits refreshing the output sequence.
+        var generation = SessionGeneration.Normalize(session.StartedAt);
+        ProviderDialogObservation? first = null;
+        for (var attempt = 1; ; attempt++)
+        {
+            var (observation, screen) = await ObserveDialogScreenAsync(sessionId, ct);
+            var request = ProviderDialogObservationService.Request(observation, sessionId, generation, input)
+                with { TaskLaunch = taskLaunch };
+            if (first is not null && (first.RuntimeEpoch != observation!.RuntimeEpoch
+                || first.InputRevision != observation.InputRevision))
+                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.StaleObservation);
+            if (correction && input != "\r" && (screen is null || !ClaudeScreen.TryReadComposer(screen, out var composer)
+                || !ClaudeScreen.ComposerContentIsEmpty(composer)))
+                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
+            var result = await WriteConditionalAsync(sessionId, request, ct);
+            if (correction && result.Outcome == ConditionalInputOutcomes.StaleObservation && attempt < 3)
+            {
+                first ??= observation;
+                continue;
+            }
+            ProviderDialogObservationService.RequireWritten(result);
+            var submitted = RecordTerminalInput(sessionId, input);
+            if (submitted && trackManualTurn) TryStartManualTurnTracking(sessionId, observation!.OutputSequence);
+            return;
+        }
diff --git a/server/Application/Services/AgentTaskReplyService.cs b/server/Application/Services/AgentTaskReplyService.cs
index 39b5baa3d3..5a419fa308 100644
--- a/server/Application/Services/AgentTaskReplyService.cs
+++ b/server/Application/Services/AgentTaskReplyService.cs
@@ -3194 +3194 @@ public sealed partial class AgentTaskReplyService
-    /// CARD-2719: when each refinement still Pending on the delegate's session was queued. Interrupt
+    /// CARD-2719: when each pending or typed but unconfirmed refinement was queued. Interrupt
@@ -3202 +3202 @@ public sealed partial class AgentTaskReplyService
-        var rows = await db.ListPendingByKeyPrefixAsync(sessionId, interrupt, AgentTaskInputService.ConversationKeyPrefix(taskId), ct);
+        var rows = await db.ListUnconfirmedByKeyPrefixAsync(sessionId, interrupt, AgentTaskInputService.ConversationKeyPrefix(taskId), ct);
diff --git a/server/Application/Services/SessionMessageQueueService.cs b/server/Application/Services/SessionMessageQueueService.cs
index fb00ea7d15..b63ff2b7f4 100644
--- a/server/Application/Services/SessionMessageQueueService.cs
+++ b/server/Application/Services/SessionMessageQueueService.cs
@@ -1738 +1738 @@ public sealed partial class SessionMessageQueueService
-    // A queue snapshot can describe a hold. Only a receipt from this call can acknowledge send-now.
+    // A queue snapshot can describe a hold. Confirmation includes reconciliation of an earlier attempt.
@@ -1747,0 +1748,9 @@ public sealed partial class SessionMessageQueueService
+    private async Task<SessionQueueDto> ReconciledQueueAsync(Guid sessionId, SessionQueuedMessage message, CancellationToken ct)
+    {
+        var queue = await GetQueueAsync(sessionId, ct);
+        await PublishQueueChangedAsync(queue, ct);
+        return message.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed
+            ? queue with { LastDelivery = ToReceipt(DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript)) }
+            : queue;
+    }
+
@@ -1755,0 +1765,11 @@ public sealed partial class SessionMessageQueueService
+    private async Task<bool> CorrectionComposerClearAsync(
+        Guid sessionId, AgentKind kind, SessionQueuedMessage message, CancellationToken ct) => kind switch
+    {
+        AgentKind.ClaudeCode => (await ClassifyTypedComposerAsync(
+            sessionId, kind, [(message.Id, message.Body)], ct)).Finding == TypedComposerFinding.Clear,
+        AgentKind.Grok => GrokComposerScreen.Classify(
+            (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen) == GrokComposerState.Empty,
+        _ => await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } screen
+            && DeliveryEvidenceFor(kind).CanAcceptCorrection(screen.RenderedScreen),
+    };
+
@@ -1807,5 +1827 @@ public sealed partial class SessionMessageQueueService
-            {
-                var confirmed = await GetQueueAsync(sessionId, ct);
-                await PublishQueueChangedAsync(confirmed, ct);
-                return confirmed;
-            }
+                return await ReconciledQueueAsync(sessionId, message, ct);
@@ -1821,18 +1836,0 @@ public sealed partial class SessionMessageQueueService
-            if (correction)
-            {
-                if (WasTyped(message, session.AgentKind))
-                    throw new ConflictException(SendNowHold("Correction already attempted, awaiting transcript", message.CreatedAt));
-                var clear = session.AgentKind switch
-                {
-                    AgentKind.ClaudeCode => (await ClassifyTypedComposerAsync(
-                        sessionId, session.AgentKind, [(message.Id, message.Body)], ct)).Finding == TypedComposerFinding.Clear,
-                    AgentKind.Grok => GrokComposerScreen.Classify(
-                        (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen) == GrokComposerState.Empty,
-                    _ => await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } screen
-                        && DeliveryEvidenceFor(session.AgentKind).CanAcceptCorrection(screen.RenderedScreen),
-                };
-                if (!clear)
-                    throw new ConflictException(SendNowHold(
-                        $"{session.AgentKind} has a draft or no readable empty composer", message.CreatedAt));
-            }
-
@@ -1841 +1839,5 @@ public sealed partial class SessionMessageQueueService
-                return await GetQueueAsync(sessionId, ct);
+                return await ReconciledQueueAsync(sessionId, message, ct);
+
+            if (correction && !await CorrectionComposerClearAsync(sessionId, session.AgentKind, message, ct))
+                throw new ConflictException(SendNowHold(
+                    $"{session.AgentKind} has a draft or no readable empty composer", message.CreatedAt));
@@ -1906 +1908 @@ public sealed partial class SessionMessageQueueService
-            if (outcome.Verdict == DeliveryVerdict.ModalBlocked)
+            if (outcome.Verdict is DeliveryVerdict.ModalBlocked or DeliveryVerdict.BackendUnreachable)
@@ -1912,0 +1915,2 @@ public sealed partial class SessionMessageQueueService
+                if (outcome.Verdict == DeliveryVerdict.BackendUnreachable)
+                    throw new ConflictException(SendNowHold("Herdr unreachable, no input sent", message.CreatedAt));
@@ -1936,0 +1941,6 @@ public sealed partial class SessionMessageQueueService
+                if (outcome.Verdict == DeliveryVerdict.NoComposerEvidence && !outcome.SubmitWithheld)
+                {
+                    // Enter was withheld. Keep the floor and attempt for composer-aware recovery.
+                    await RevertRunAsync(store, [message]);
+                    throw new ConflictException(SendNowHold("Correction not submitted, queued for recovery", message.CreatedAt));
+                }
@@ -3087,0 +3098,12 @@ public sealed partial class SessionMessageQueueService
+        // A private draft is never evidence that a correction is ready for Enter.
+        var correction = sessionKind == AgentKind.ClaudeCode && IsCorrection(head);
+        if (correction)
+        {
+            if (!await CorrectionComposerClearAsync(sessionId, sessionKind, head, ct))
+            {
+                if (WasTyped(head, sessionKind) && !DeliveryGenerationChanged(head, sessionGeneration)
+                    && await CorrectionInComposerAsync(sessionId, sessionKind, body, ct))
+                    return await EnterOnlyConfirmLockedAsync(store, sessionId, run, body, ct, ceilings);
+                return FlushResult.Nothing;
+            }
+        }
@@ -3089 +3111 @@ public sealed partial class SessionMessageQueueService
-        if (run.Any(m => WasTyped(m, sessionKind))
+        else if (run.Any(m => WasTyped(m, sessionKind))
@@ -3165 +3187 @@ public sealed partial class SessionMessageQueueService
-                taskLaunch: target.TaskLaunch);
+                correction: correction, overlayRecovery: !correction, taskLaunch: target.TaskLaunch);
@@ -3452,0 +3475,4 @@ public sealed partial class SessionMessageQueueService
+        // A delayed Claude tool boundary can be present in the runner before it is stored here.
+        if (kind == AgentKind.ClaudeCode && pending.Any(m => IsCorrection(m) && WasTyped(m, AgentKind.ClaudeCode)))
+            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
+
@@ -3465 +3491,3 @@ public sealed partial class SessionMessageQueueService
-            var requirePrompt = StandingResumeNote.IsNote(m) || IsCorrection(m);
+            var correction = IsCorrection(m);
+            var queuedCorrection = kind == AgentKind.ClaudeCode && correction;
+            var requirePrompt = StandingResumeNote.IsNote(m) || correction;
@@ -3467 +3495 @@ public sealed partial class SessionMessageQueueService
-                || (m.DeliveryAttempts == 0 && !(pointer && m.LastDeliveryStartedAt != null)))
+                || (m.DeliveryAttempts == 0 && !((pointer || queuedCorrection) && m.LastDeliveryStartedAt != null)))
@@ -3480 +3508 @@ public sealed partial class SessionMessageQueueService
-                match = await TryFindConfirmingRecordAsync(store, sessionId, m.Body, floor, ct, requirePrompt);
+                match = await TryFindConfirmingRecordAsync(store, sessionId, m.Body, floor, ct, requirePrompt, queuedCorrection);
@@ -3486 +3514 @@ public sealed partial class SessionMessageQueueService
-                    store, sessionId, m.Body, started - tolerance, ct, requirePrompt);
+                    store, sessionId, m.Body, started - tolerance, ct, requirePrompt, queuedCorrection);
@@ -3816 +3843,0 @@ public sealed partial class SessionMessageQueueService
-        retainOnClear |= remaining.Any(IsCorrection);
@@ -3833 +3860,5 @@ public sealed partial class SessionMessageQueueService
-                if (retainOnClear && (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } freshSnapshot
+                if (IsCorrection(remaining[0]))
+                {
+                    if (!await CorrectionInComposerAsync(sessionId, sessionKind, body, ct)) return FlushResult.Nothing;
+                }
+                else if (retainOnClear && (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } freshSnapshot
@@ -3870,0 +3902,6 @@ public sealed partial class SessionMessageQueueService
+    private async Task<bool> CorrectionInComposerAsync(Guid sessionId, AgentKind kind, string body, CancellationToken ct) =>
+        kind == AgentKind.ClaudeCode
+        && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot
+        && ClaudeScreen.TryReadComposer(snapshot.RenderedScreen, out var composer)
+        && PromptSubmissionMatch.Normalize(composer) == PromptSubmissionMatch.Normalize(body);
+
@@ -3919 +3956,2 @@ public sealed partial class SessionMessageQueueService
-            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: await TaskLaunchForAsync(store, head, ct));
+            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: await TaskLaunchForAsync(store, head, ct),
+                correction: IsCorrection(head));
@@ -3945 +3983 @@ public sealed partial class SessionMessageQueueService
-                resumeNote: StandingResumeNote.IsNote(head));
+                resumeNote: StandingResumeNote.IsNote(head), correction: IsCorrection(head));
@@ -4617 +4655 @@ public sealed partial class SessionMessageQueueService
-            await _runtime.SendInputAsync(sessionId, payload, ct, taskLaunch: taskLaunch);
+            await _runtime.SendInputAsync(sessionId, payload, ct, taskLaunch: taskLaunch, correction: correction);
@@ -4700 +4738 @@ public sealed partial class SessionMessageQueueService
-            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: taskLaunch);
+            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: taskLaunch, correction: correction);
@@ -4785,0 +4824 @@ public sealed partial class SessionMessageQueueService
+        var queuedCorrection = correction && kind == AgentKind.ClaudeCode;
@@ -4830 +4869 @@ public sealed partial class SessionMessageQueueService
-                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, fullInline)
+                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, fullInline, queuedCorrection)
@@ -4832 +4871 @@ public sealed partial class SessionMessageQueueService
-                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, fullInline);
+                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, fullInline, queuedCorrection);
@@ -4996,3 +5035,8 @@ public sealed partial class SessionMessageQueueService
-            var mayReEnter = !correction && entersSent < _verification.SubmitAttempts
-                && UtcNow() - lastEnter >= reEnterAfter
-                && (observable || !sawPositiveSubmit);
+            var mayReEnter = entersSent < _verification.SubmitAttempts
+                && UtcNow() - lastEnter >= reEnterAfter && (observable || !sawPositiveSubmit);
+            if (mayReEnter && correction)
+            {
+                // A busy Claude can swallow Enter. A redraw or an unrelated draft never authorises another.
+                lastEnter = UtcNow();
+                mayReEnter = queuedCorrection && await CorrectionInComposerAsync(sessionId, AgentKind.ClaudeCode, body, ct);
+            }
@@ -5043 +5087 @@ public sealed partial class SessionMessageQueueService
-                        await _runtime.SendInputAsync(sessionId, "\r", ct);
+                        await _runtime.SendInputAsync(sessionId, "\r", ct, correction: correction);
@@ -5068 +5112,2 @@ public sealed partial class SessionMessageQueueService
-        Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false)
+        Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct,
+        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
@@ -5072 +5117 @@ public sealed partial class SessionMessageQueueService
-        return await TryFindUnobservableConfirmingRecordAsync(store, sessionId, body, confirmFrom, ct, requireCompleteUserPrompt);
+        return await TryFindUnobservableConfirmingRecordAsync(store, sessionId, body, confirmFrom, ct, requireCompleteUserPrompt, queuedCorrection);
@@ -5076 +5121,2 @@ public sealed partial class SessionMessageQueueService
-        ISessionMessageQueueStore store, Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false)
+        ISessionMessageQueueStore store, Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct,
+        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
@@ -5081 +5127 @@ public sealed partial class SessionMessageQueueService
-            sessionId, confirmFrom, fullInline || channelPrompt, ct);
+            sessionId, confirmFrom, (fullInline && !queuedCorrection) || channelPrompt, ct);
@@ -5244 +5290,2 @@ public sealed partial class SessionMessageQueueService
-        Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false)
+        Guid sessionId, string body, long baselineSequence, CancellationToken ct,
+        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
@@ -5248 +5295 @@ public sealed partial class SessionMessageQueueService
-        return await TryFindConfirmingRecordAsync(store, sessionId, body, baselineSequence, ct, requireCompleteUserPrompt);
+        return await TryFindConfirmingRecordAsync(store, sessionId, body, baselineSequence, ct, requireCompleteUserPrompt, queuedCorrection);
@@ -5252 +5299,2 @@ public sealed partial class SessionMessageQueueService
-        ISessionMessageQueueStore store, Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false)
+        ISessionMessageQueueStore store, Guid sessionId, string body, long baselineSequence, CancellationToken ct,
+        bool requireCompleteUserPrompt = false, bool queuedCorrection = false)
@@ -5260 +5308 @@ public sealed partial class SessionMessageQueueService
-            sessionId, baselineSequence, fullInline || channelPrompt, ct);
+            sessionId, baselineSequence, (fullInline && !queuedCorrection) || channelPrompt, ct);
@@ -5269,0 +5318,3 @@ public sealed partial class SessionMessageQueueService
+            // Claude consumes a correction as queued_command. The broader candidate query
+            // also admits Grok answers, which cannot confirm a complete prompt.
+            if (fullInline && candidate.Kind == TranscriptKinds.ToolResult) continue;
diff --git a/server/Infrastructure/Data/AgentTaskReplyStore.cs b/server/Infrastructure/Data/AgentTaskReplyStore.cs
index 5918687d47..f719d6712c 100644
--- a/server/Infrastructure/Data/AgentTaskReplyStore.cs
+++ b/server/Infrastructure/Data/AgentTaskReplyStore.cs
@@ -306 +306 @@ public sealed class AgentTaskReplyStore(AppDbContext db) : IAgentTaskReplyStore
-    public Task<List<SessionQueuedMessage>> ListPendingByKeyPrefixAsync(
+    public Task<List<SessionQueuedMessage>> ListUnconfirmedByKeyPrefixAsync(
@@ -309 +309,3 @@ public sealed class AgentTaskReplyStore(AppDbContext db) : IAgentTaskReplyStore
-            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending && m.ConversationKey != null
+            .Where(m => m.AgentSessionId == sessionId && m.ConversationKey != null
+                && (m.Status == QueuedMessageStatus.Pending
+                    || m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null && m.DeliveryAttempts > 0)
```
