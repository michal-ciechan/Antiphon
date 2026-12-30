# CARD-2889 Claude paste receipts

Use one recorded-text parser for the Claude 2.1.354 envelope. Preserve the original
sent body and all queue, file and digest ownership checks. An exact refinement
receipt, including an already stored one, ends the attempt. A shorter receipt
and a changed or enlarged one both park without a second copy and explain why.

- V-1 replays the six REFINEMENT lines from session 82a36da9-8e8c-4e78-b6de-ff1255297824.
  Enqueue and remove stay inert. Check the real CLI shape against the busy fake.
- V-2 checks Claude candidate adoption against the input log.
- V-3 covers immediate confirmation, parked recovery, Send now, the following
  row, conflicting bodies, tag boundaries and other providers.
- V-4 checks carried pointers, expiry, file contents and digest mismatches.
- R-1 runs the affected queue, transcript and receipt classes across their owning projects.
- R-2 runs matched impact rows and repository guards. Native Windows witnesses remain due there.

The green selection combines the named impact and direct caller classes by
owning project. One running test row can share time with one project build.
Run an analyzer-enabled build of Antiphon.Tests at the end to compile server,
runner and FakeClaude together. The two added enum values use the existing
storage. No migration or OS-specific product branch changes. Candidate controls
are in [the unbound list](../mutations/2026-12-29-card-2889-candidates.md).

CP-45 covers the 19 ordinary caller classes. The separate opt-in Windows
CLI witness is `tests/Antiphon.Tests` with
`/*/Antiphon.Tests.Agents/SpecialistToolPolicyTests/*` (RealCliStubProxy).
The similarly named standing-session unit class has no CLI or queue call.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Server.SessionQueue.Tests | stored | `/*/*/SessionMessageQueueDeliveryVerificationTests/C2889_*` | V-3 | Parked and wrong verdict | 11 | 4 |
| CP-2 | Red | tests/Antiphon.Tests.Tui | replay | `/*/*/(TranscriptNormalizerTests*)\|(Card1277PtyHostFixtureTests*)/C2889_*` | V-1 | Wrapped and fake shape | 8 | 3 |
| CP-3 | Red | tests/Antiphon.SessionRunner.Tests | probe | `/*/*/CandidateProbeRetentionTests/C2889_*` | V-2 | Missing C4 | 3 | 2 |
| CP-4 | Red | tests/Antiphon.Server.LandDelivery.Tests | pointer | `/*/*/AgentTaskLandReceiptPointerTests/C2880_A_note_typed_as_a_pointer_is_confirmed_by_its_own_receipt_only*` | V-4 | Existing containment control | 33 | 4 |
| CP-5 | Final | tests/Antiphon.Server.SessionQueue.Tests | sessionqueue | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(C2719CallerNoteCollectTests*)\|(C2832HeldMessagePageTests*)\|(C2837ParkedPageTests*)\|(C2837ParkedTextTests*)\|(C2850ForgottenAttemptTests*)\|(C2878PruneTests*)\|(C2880MovedSpillTests*)\|(CompletionNoteDurableSweepTests*)\|(DeliveryFailurePageTests*)\|(LegacyCheckNotePublicationTests*)\|(LinkedUnattemptedQueueWakeTests*)\|(ParkedMessageSweepServiceTests*)\|(PendingNoteWithholdTests*)\|(QueuedInputWatchdogTests*)\|(QueuedInputWatchdogUnitTests*)\|(SessionMessageQueueCodexPointerTests*)\|(SessionMessageQueueDeliveredSpillRecoveryTests*)\|(SessionMessageQueueDeliveredSpillTests*)\|(SessionMessageQueueDeliveryVerificationTests*)\|(SessionMessageQueueInterruptedAttemptTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionMessageQueueServiceTests*)\|(SessionMessageQueueSpillTests*)\|(TurnEndGapRestartDeliveryTests*)/*` | V-3 | Pass | 25 | 15 |
| CP-6 | Final | tests/Antiphon.Tests.Tui | tests-tui | `/*/*/(Card1277PtyHostFixtureTests*)\|(CodexCliObservationGapTests*)\|(TranscriptNormalizerTests*)\|(TuiProcessSpawnLimitTests*)/*` | V-1 | Pass | 4 | 6 |
| CP-7 | Final | tests/Antiphon.SessionRunner.Tests | sessionrunner | `/*/*/(CandidateProbeRetentionTests*)\|(PromptSubmissionMatchTests*)\|(TranscriptAdoptionSafetyTests*)/*` | V-2 | Pass | 3 | 4 |
| CP-8 | Final | tests/Antiphon.Server.LandDelivery.Tests | landdelivery | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandMonitoringTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandQueueAgingTests*)\|(AgentTaskLandQueuedReceiptTests*)\|(AgentTaskLandReceiptPointerTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)\|(AgentTaskLandSweepTests*)\|(C0747LandReceiptReplayTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | V-4 | Pass | 15 | 10 |
| CP-9 | Final | tests/Antiphon.Tests | tests | `/*/*/(AgentTaskCatchUpSettlementTests*)\|(AgentTaskDeadSessionReconciliationTests*)\|(AgentTaskDispatchBaseGuardTests*)\|(AgentTaskMidTurnRefineTests*)\|(AgentTaskRefineTests*)\|(AgentTaskReplyIntegrationTests*)\|(AgentTaskReuseEnqueueTests*)\|(BootStallDocumentationTests*)\|(C0747LandNoteExpireEndpointTests*)\|(C1729LayeringGuardTests*)\|(ChannelBridgeTests*)\|(ChannelFollowUpAttachmentTests*)\|(ChannelMachineTurnTextTests*)\|(ChannelOutboundRecoveryTests*)\|(ChannelOutboundUnifiedPathTests*)\|(ChannelOutboundUnifiedTransportTests*)\|(ChannelPromptCorrelationTests*)\|(ChannelPromptCorrelationUnitTests*)\|(ChannelReplyDispatcherUnitTests*)\|(ChannelReplyDurabilityTests*)\|(ChannelReplyLateConfirmDispatchTests*)\|(CheckNoteDeliveryHandoffTests*)\|(CodexBootPointerCanaryTests*)\|(DelegationDispatchRecoveryBoundaryTests*)\|(DispatchBaseNotificationTests*)\|(MechanicalPcContractTests*)\|(NativeLinuxPolicyWitnessTests*)\|(OutputDistillationApplyRaceTests*)\|(OutputDistillationDeliveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(SessionRunnerAbsenceEvidenceDocumentationTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(StandingBootDocumentationTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestLaneCategoryGuardTests*)/*` | R-1, R-2 | Pass | 38 | 15 |
| CP-10 | Final | tests/Antiphon.Server.Specialists.Tests | specialists | `/*/*/(SpecialistAttemptEvidenceTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-11 | Final | tests/Antiphon.Server.Sessions.Tests | sessions | `/*/*/(AgentSessionCancelledTurnTests*)\|(AgentSessionRuntimeTests*)\|(AgentSystemPromptLaunchTests*)\|(CodexStartupDeliveryTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(RunnerClaudeFinalLaunchArgvTests*)\|(SessionQueueReceiptPlumbingTests*)\|(SessionRuntimeActionRecoveryTests*)\|(SessionRuntimeActionRoutingTests*)\|(SessionRuntimeActionTests*)\|(SessionStatePinQueryTests*)\|(SessionTerminationSourcePersistenceTests*)\|(TranscriptPromptSpanTests*)\|(TranscriptPromptSpanUnitTests*)/*` | R-1, R-2 | Pass | 15 | 10 |
| CP-12 | Final | tests/Antiphon.Server.ReceiptScan.Tests | receiptscan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(ReceiptScanDestinationTests*)/*` | R-1, R-2 | Pass | 4 | 6 |
| CP-13 | Final | tests/Antiphon.Server.StandingSessions.Tests | standingsessions | `/*/*/(AgentAttachHerdrTests*)\|(SpecialistInputTransportTests*)\|(StandingResumeReceiptReadinessTests*)\|(StandingSessionQueueSwitchTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | R-1, R-2 | Pass | 5 | 6 |
| CP-14 | Final | tests/Antiphon.Server.PhoneHome.Tests | phonehome | `/*/*/(DurableRunnerSpillReceiptTests*)\|(PhoneHomeOutageMentionTests*)\|(RemoteCompletionSpillTests*)/*` | R-1, R-2 | Pass | 3 | 4 |
| CP-15 | Final | tests/Antiphon.E2E | e2e | `/*/*/(LandDeliveryFixtureProbeTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-16 | Final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/(AttentionServiceTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-17 | Final | tests/Antiphon.Server.CapacityAdmission.Tests | capacityadmission | `/*/*/(ReceiptFailureDeliveryTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-18 | Final | tests/Antiphon.Server.CapacityRecovery.Tests | capacityrecovery | `/*/*/(CapacityRecoveryQueueTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-19 | Final | tests/Antiphon.Server.Channels.Tests | channels | `/*/*/(ChannelInboundRecoveryTests*)\|(ChannelPasteCollapseSpillTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-20 | Final | tests/Antiphon.Server.DataRetention.Tests | dataretention | `/*/*/(C0747QueueRowExpiryTests*)\|(DataRetentionServiceTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-21 | Final | tests/Antiphon.Server.DispatchConcurrency.Tests | dispatchconcurrency | `/*/*/(DispatchConcurrencyDispatchTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-22 | Final | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/(ExpectationDebtTests*)\|(ExpectationDirectDeliveryTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-23 | Final | tests/Antiphon.Server.Herdr.Tests | herdr | `/*/*/(HerdrAlwaysOnChannelParityTests*)\|(HerdrPaneDisposalApplicationTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-24 | Final | tests/Antiphon.Server.Hosting.Tests | hosting | `/*/*/(EfProductionClockQueryTests*)\|(SessionQueueAbandonTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-25 | Final | tests/Antiphon.Server.LandCleanup.Tests | landcleanup | `/*/*/(AgentTaskLandPersistenceFailureTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-26 | Final | tests/Antiphon.Server.LandPublication.Tests | landpublication | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(AgentTaskLandPublicationTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-27 | Final | tests/Antiphon.Server.OutboundDelivery.Tests | outbounddelivery | `/*/*/(ChannelOutboundFailureRecordingTests*)\|(ChannelOutboundTrailingRecoveryTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-28 | Final | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-29 | Final | tests/Antiphon.Server.PostLandMutation.Tests | postlandmutation | `/*/*/(PostLandMutationDeliveryTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-30 | Final | tests/Antiphon.Server.ReviewEvidence.Tests | reviewevidence | `/*/*/(LandEvidenceWarningDeliveryTests*)\|(ReviewEvidenceDeliveryTests*)\|(VerificationRoundDeliveryTests*)/*` | R-1, R-2 | Pass | 3 | 4 |
| CP-31 | Final | tests/Antiphon.Server.RunnerCapacity.Tests | runnercapacity | `/*/*/(TerminalRunnerSeatReservationPolicyTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-32 | Final | tests/Antiphon.Server.RunnerSettlement.Tests | runnersettlement | `/*/*/(C0824RefOnlyLandingTests*)\|(C0824RefOnlyReceiptTests*)\|(PendingSettlementDeliveryTests*)\|(RunnerTaskSettlementTests*)/*` | R-1, R-2 | Pass | 4 | 6 |
| CP-33 | Final | tests/Antiphon.Server.TaskChecks.Tests | taskchecks | `/*/*/(AgentTaskCheckSweepTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-34 | Final | tests/Antiphon.Server.TaskParking.Tests | taskparking | `/*/*/(BlockedTaskParkDeliveryTests*)\|(TaskSupervisionReceiptTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-35 | Final | tests/Antiphon.Server.WorktreeCleanup.Tests | worktreecleanup | `/*/*/(WorktreeLandingCleanupRetryTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-36 | Final | tests/Antiphon.Tests.Invariants | tests-invariants | `/*/*/(TestFixtureCleanupGuardTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-37 | Final | tests/Antiphon.Tests.Release | tests-release | `/*/*/(IncrementalSelectionSoundnessInvariantTests*)\|(RcInputOwnersMapTests*)/*` | R-1, R-2 | Pass | 2 | 4 |
| CP-38 | Final | tests/Antiphon.Tests.Scripts | tests-scripts | `/*/*/(ImpactedClassesSelectorTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-39 | Final | tests/Antiphon.Server.ContextCompaction.Tests | contextcompaction | `/*/*/(CheckCompactionReceiptTests*)/*` | R-1, R-2 | Pass | 1 | 4 |
| CP-40 | Repair | tests/Antiphon.Tests | documentation | `/*/*/(RcBridgeProbePlatformTests*)\|(RunnerBranchContractDocumentationTests*)/*` | R-2 | Pass | 2 | 4 |
| CP-41 | Repair | tests/Antiphon.Tests.Invariants | documentation | `/*/*/(BlockedTaskParkProjectionTests*)\|(MidTurnInterruptDocumentationTests*)/*` | R-2 | Pass | 2 | 4 |
| CP-42 | Repair | tests/Antiphon.SessionRunner.Tests | documentation | `/*/*/(C1818GcOwnerRobustnessTests*)/*` | R-2 | Pass | 1 | 4 |
| CP-43 | Callers | tests/Antiphon.Server.PhoneHome.Tests | phonehome | `/*/*/(C0682CorrectionTests*)\|(MultiRunnerRecoveryTests*)\|(PhoneHomeImmediateSendTests*)\|(PhoneHomeLaunchTransportTests*)\|(PhoneHomePendingInventoryTests*)\|(PhoneHomeQueuedTurnTests*)\|(PhoneHomeStrandedQueueTests*)\|(PhoneHomeTaskDispatchProjectionTests*)/*` | R-1 | Pass | 8 | 10 |
| CP-44 | Callers | tests/Antiphon.Server.SessionQueue.Tests | sessionqueue | `/*/*/(C2742OverflowRecoveryTests*)\|(C2742RefundedTypingTests*)\|(C2742SwallowedEnterTests*)\|(C2742UnconfirmedTypingAlarmTests*)\|(C2785RefusedReEnterTests*)\|(C2809RefocusAlwaysOnTests*)\|(C2821SendNowUnreadableScreenTests*)\|(C2822InterruptedBriefTests*)\|(C2822PersonsDraftTests*)\|(C2825GrokRunningTurnTests*)\|(C2835FrozenGrokTests*)\|(C2836RepeatedEnterTests*)\|(C2878FoldTests*)\|(DeliveryUnverifiedDiagnosticTests*)\|(PolledCompletionNoteShrinkTests*)\|(QueueDeliveryRealTimeTests*)\|(ReadyGateFailureNoticeDeliveryTests*)\|(SessionGenerationDeliveryOverlapTests*)\|(SessionMessageQueueBootWedgeTests*)\|(SessionMessageQueueSupervisionTests*)\|(SessionMessageQueueUnreadableDialogTests*)\|(SessionMessageQueueWedgedHeadTests*)/*` | R-1 | Pass | 22 | 18 |
| CP-45 | Callers | tests/Antiphon.Tests | tests | `/*/*/(AgentTaskInputFallbackTests*)\|(AgentTaskInputSpillTests*)\|(AgentTaskPoolTests*)\|(AgentTaskSettlementRaceTests*)\|(C2800LaunchNoteTests*)\|(CallerWakeTests*)\|(ChannelBatchingTests*)\|(ChannelOutboundDeliveryTests*)\|(ChannelOutboundDispatchIntegrationTests*)\|(CheckNoteDeliveryHandoffWorkerTests*)\|(ClosingReportNudgeLifecycleTests*)\|(DispatcherSiblingInspectionSchedulingTests*)\|(GitHubReviewPickupAdmissionTests*)\|(HerdrQueueReplyTests*)\|(ReviewLayerReviewerCountTests*)\|(RolePolicyToolBundleDispatchTests*)\|(RoutingExhaustedPlacementTests*)\|(SettlementLockOrderTests*)\|(WatchdogServiceTests*)/*` | R-1 | Pass | 20 | 18 |
| CP-46 | Callers | tests/Antiphon.Server.Sessions.Tests | sessions | `/*/*/(AgentSessionLaunchFailureTests*)\|(AgentSessionLaunchQueueOwnershipTests*)\|(GrokRulesChannelTests*)\|(GrokRulesMidTurnReachTests*)\|(GrokRulesQueueBarrierTests*)\|(GrokRulesReceiptTests*)\|(StaleWorkingTranscriptWatchdogTests*)/*` | R-1 | Pass | 7 | 10 |
| CP-47 | Callers | tests/Antiphon.Server.CapacityAdmission.Tests | capacityadmission | `/*/*/(PostClaimCallerNoteTests*)\|(ProviderQuotaRefusalAcceptanceTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-48 | Callers | tests/Antiphon.Server.CapacityRecovery.Tests | capacityrecovery | `/*/*/(CapacityObsoleteQueueTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-49 | Callers | tests/Antiphon.Server.ContextCompaction.Tests | contextcompaction | `/*/*/(CompactionRecoveryTests*)\|(ContextCompactionSweepTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-50 | Callers | tests/Antiphon.Server.DataRetention.Tests | dataretention | `/*/*/(ChannelOutboundRetentionTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-51 | Callers | tests/Antiphon.Server.Distillation.Tests | distillation | `/*/*/(OutputDistillationDeadlineTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-52 | Callers | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/(ExpectationHoldReleaseEndpointTests*)\|(ExpectationWatchdogScenarioTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-53 | Callers | tests/Antiphon.Server.InstructionBundles.Tests | instructionbundles | `/*/*/(RefocusBriefIdentityTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-54 | Callers | tests/Antiphon.Server.Orchestrator.Tests | orchestrator | `/*/*/(OrchestratorInstructionsRefreshTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-55 | Callers | tests/Antiphon.Server.OutboundDelivery.Tests | outbounddelivery | `/*/*/(ChannelOutboundDiscoveryTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-56 | Callers | tests/Antiphon.Server.Projects.Tests | projects | `/*/*/(ProjectCascadeForeignKeyTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-57 | Callers | tests/Antiphon.Server.RemoteControl.Tests | remotecontrol | `/*/*/(RemoteControlMaintenanceQueueTests*)\|(RemoteControlRecoveryPtyIntegrationTests*)\|(RemoteControlRecoveryTests*)/*` | R-1 | Pass | 3 | 6 |
| CP-58 | Callers | tests/Antiphon.Server.ReviewWeb.Tests | reviewweb | `/*/*/(ReviewPackDispatchApiTests*)\|(ReviewSignInApiTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-59 | Callers | tests/Antiphon.Server.RunnerCapacity.Tests | runnercapacity | `/*/*/(DefaultRunnerRerouteTests*)\|(RunnerAlarmDeliveryTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-60 | Callers | tests/Antiphon.Server.RunnerSettlement.Tests | runnersettlement | `/*/*/(PhoneHomeRollingRunnerTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-61 | Callers | tests/Antiphon.Server.Supervision.Tests | supervision | `/*/*/(PermissionWaitTests*)\|(StandingBootQueueWitnessTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-62 | Callers | tests/Antiphon.Server.TaskCommits.Tests | taskcommits | `/*/*/(AgentTaskCommitEndpointTests*)\|(MatrixChildReceiptTests*)/*` | R-1 | Pass | 2 | 6 |
| CP-63 | Callers | tests/Antiphon.Server.TaskParking.Tests | taskparking | `/*/*/(C1081BlockedCeilingTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-64 | Callers | tests/Antiphon.Server.WorktreeCleanup.Tests | worktreecleanup | `/*/*/(WorktreeRetirementRaceTests*)/*` | R-1 | Pass | 1 | 6 |
| CP-65 | Callers | tests/Antiphon.Tests.Tui | tests-tui | `/*/*/(ClaudeDialogDeliveryTests*)\|(CodexCliObservationTests*)\|(GrokStartupReadyOrderingTests*)/*` | R-1 | Pass | 3 | 6 |
