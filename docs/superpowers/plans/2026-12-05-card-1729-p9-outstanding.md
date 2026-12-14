# CARD-1729 Phase 9 round (d): outstanding EF-using Application files

Snapshot of origin/master on 2026-12-05 (commit 6ddce9b30c): every file under
`server/Application` that still references `Microsoft.EntityFrameworkCore` or `AppDbContext` (204 files).
Regenerate the live set with:

    git grep -l -E 'Microsoft\.EntityFrameworkCore|AppDbContext' origin/master -- server/Application

Some rows are interfaces, models or wiring rather than class-(d) services; skip a row that has no
persistence to move and mark it `n/a`.

## Two agents, two ends

- **Top agent** (Codex in `C:\src\antiphon-wt-e`, branches `wip/card-1729-p9-dNN`) takes the ranked
  candidate order carried in the plan doc's "Round (d) batch NN result" sections
  (`docs/superpowers/plans/2026-12-01-card-1729-phase5-6.md`).
- **Bottom agent** works UP this table from the last row, branches `wip/card-1729-p9-zNN`.

## Shared branch

All Phase 9 work goes to the shared branch `card-1729-p9` on origin, never straight to master.
Each agent branches its batch off `origin/card-1729-p9`, rebases onto it before pushing
(`git push origin HEAD:card-1729-p9`), and never merges. Once a day the operator lands the branch on
master: rebase `card-1729-p9` onto `origin/master`, run the checks, fast-forward master to it, then
force-with-lease the branch to the same commit. After a landing, rebase local work with
`git rebase origin/card-1729-p9` (commits already landed are skipped automatically).

## Claim protocol

1. Before starting, `git fetch` and re-read this file on origin/master. Skip any row not `open`.
2. Claim by changing the row's status to `claimed: bottom zNN` (or `top dNN`), commit only this
   file, rebase on origin/card-1729-p9 and push it to that branch straight away, before writing code. If the push loses a race,
   re-read and pick again.
3. When the batch is pushed to `card-1729-p9`, set the row to `done: <commit>` in the same push.
4. Conflicts: in this file keep both sides' status changes; `tests/derived-impact-index.json` is
   generated (take master's copy and regenerate); in the plan doc's Phase 9 section keep both result
   blocks; shared ports (`IUnitOfWork`, `IRowLocks`, `IAdvisoryLocks`, `ISetBasedWriter`), DI
   registration and test helpers need a real merge.

| File | Status |
|---|---|
| `server/Application/Interfaces/IReviewStore.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Cache/ReviewModelCacheExplainer.cs` | done: 21dce1d76f (bottom z16) |
| `server/Application/Review/Cache/ReviewModelCacheStore.cs` | done: 21dce1d76f (bottom z16) |
| `server/Application/Review/DelegationReviewAgentRunner.cs` | done: 785ea92ddb (bottom z16) |
| `server/Application/Review/Execution/ReviewDecideSteps.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewFixVerifySteps.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewGateSummary.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewIntakeSteps.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewReviewSteps.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewSelectionSteps.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewStateTemplate.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewSummaryRenderer.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewTemplateHistory.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Execution/ReviewWalk.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/Learn/ReviewLearnBackfillService.cs` | done: 0639317aca (bottom z20) |
| `server/Application/Review/Learn/ReviewLearnEvalService.cs` | done: 5e0171363f (bottom z19) |
| `server/Application/Review/Learn/ReviewLearnService.cs` | done: bc3a4cac3f (bottom z19) |
| `server/Application/Review/ReviewDemoSeeder.cs` | done: 1108056cb9 (bottom z16) |
| `server/Application/Review/ReviewEffectiveConfigService.cs` | done: db7413afa3 (bottom z18) |
| `server/Application/Review/ReviewEvalService.cs` | done: edfabab4c3 (bottom z17) |
| `server/Application/Review/ReviewFinalPromptService.cs` | done: 868e029e76 (bottom z18) |
| `server/Application/Review/ReviewFindingSync.cs` | done: a34623adb3 (bottom z16) |
| `server/Application/Review/ReviewIntakeResolutionService.cs` | done: 9382bad8f0 (bottom z16) |
| `server/Application/Review/ReviewModelCacheReadService.cs` | done: 21dce1d76f (bottom z16) |
| `server/Application/Review/ReviewPromptChangeService.cs` | done: 1052f2d8c3 (bottom z18) |
| `server/Application/Review/ReviewService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Review/ReviewSignIn.cs` | done: 6e2a178bf0 (bottom z15) |
| `server/Application/Review/ReviewTaskGateway.cs` | done: ebd585fd7c (bottom z16) |
| `server/Application/Review/ReviewTriggerDispatcher.cs` | n/a: EF removed by 479d6d3345 (bottom z16) |
| `server/Application/Review/ReviewWorkflowExecutor.cs` | done: ce8b0f8b70 (bottom z17) |
| `server/Application/Review/ReviewWorkflowService.cs` | done: 4d7681cb0c (bottom z16) |
| `server/Application/Review/ScheduledReviewRuns.cs` | done: a492674fb1 (bottom z15) |
| `server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs` | done: 8f57858f1b (bottom z19) |
| `server/Application/Services/AgedQueueRowExpiry.cs` | done: dc80ef9fd6 (bottom z14) |
| `server/Application/Services/AgentBundleAttachments.cs` | done: d0f39db2fd (bottom z15) |
| `server/Application/Services/AgentChannelService.cs` | done: ae32ffce6c (bottom z14) |
| `server/Application/Services/AgentControlService.cs` | done: 3ce3a904ba (grok g02) |
| `server/Application/Services/AgentFilesService.cs` | done: 91d1fa2a39 (bottom z18) |
| `server/Application/Services/AgentPinSnapshotLoader.cs` | done: f7358e1706 (bottom z14) |
| `server/Application/Services/AgentReviewCheckpointService.cs` | done: af87f50c23 (bottom z17) |
| `server/Application/Services/AgentService.cs` | done: 4ac8e778df (grok g03) |
| `server/Application/Services/AgentSessionLaunchComposer.cs` | done: 49cc830551 (bottom z18) |
| `server/Application/Services/AgentSessionLaunchQueue.cs` | done: c22b847c01 (bottom z18) |
| `server/Application/Services/AgentSessionRuntime.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentSessionRuntime.ReceiptReadiness.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentSessionService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentSupervisorService.cs` | done: 1d61b46b0c (grok g01) |
| `server/Application/Services/AgentTaskCardBinder.cs` | done: 1fdefe5edb (bottom z14) |
| `server/Application/Services/AgentTaskCheckService.cs` | done: e5c945d049 (bottom z15) |
| `server/Application/Services/AgentTaskDispatcher.Admission.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskDispatcher.AdmissionFaults.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskDispatcher.BootStall.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskDispatcher.CeilingHold.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskDispatcher.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskDispatcher.DesktopMemory.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskDispatcher.PermissionWait.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskDispatcher.PoolSupervision.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskInputService.cs` | done: 89a1776b98 (bottom z14) |
| `server/Application/Services/AgentTaskLandService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskLandSourceResolver.cs` | done: 4c3113b763 (bottom z15) |
| `server/Application/Services/AgentTaskPipelineStatusService.cs` | done: 18432c50b9 (bottom z15) |
| `server/Application/Services/AgentTaskReplyService.CeilingHold.cs` | done: aad66e79f6 (bottom z20) |
| `server/Application/Services/AgentTaskReplyService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AgentTaskWorktreeBaseResolver.cs` | done: 2ecf7c67fd (bottom z14) |
| `server/Application/Services/AgentTuiMetrics.cs` | done: 6043688301 (bottom z13) |
| `server/Application/Services/ApiErrorStubText.cs` | done: 9c06273589 (bottom z13) |
| `server/Application/Services/AppHostWatchdogStateAttentionService.cs` | done: 22966031d9 (bottom z13) |
| `server/Application/Services/AttentionService.ChannelOutbound.cs` | done: f20c1f90ab (bottom z13) |
| `server/Application/Services/AttentionService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/AttentionService.Leaks.cs` | done: f20c1f90ab (bottom z13) |
| `server/Application/Services/AttentionService.Seats.cs` | done: f20c1f90ab (bottom z13) |
| `server/Application/Services/AttentionService.Supervision.cs` | done: f20c1f90ab (bottom z13) |
| `server/Application/Services/AttentionService.TaskInputs.cs` | done: f20c1f90ab (bottom z13) |
| `server/Application/Services/AwayDigestNotifier.cs` | done: 45f66c6681 (bottom z13) |
| `server/Application/Services/AwayDigestProjection.cs` | done: 66c6361e87 (bottom z13) |
| `server/Application/Services/BlockedSeatEscalationNotifier.cs` | done: 01253bfca4 (bottom z13) |
| `server/Application/Services/BlockedTaskNotifier.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/BootPromptDeliveryHistory.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/BootReplyWatch.cs` | done: b6c16412aa (top d48) |
| `server/Application/Services/BootReplyWatchdogService.cs` | done: 107b962f6e (bottom z18) |
| `server/Application/Services/CapacityEvidence.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CapacityRecoveryService.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CapacityRecoveryService.ObsoleteConsumers.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CardCommentService.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CardDiagnosisSweep.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CardDoneArtifactRoots.cs` | n/a (bottom z12) |
| `server/Application/Services/CardLifecycleTransitions.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CardReviewService.cs` | done: 7cef715ae2 (bottom z12) |
| `server/Application/Services/CardSiblingInspectionQueue.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CardSiblingInspectionService.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CardSiblingInventory.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CardTaskSettlement.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CardWorkTransitionService.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CascadeService.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/CeilingHoldFacts.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/ChannelBridgeService.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/ChannelBridgeService.WithheldIncident.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/ChannelOutboundDiscoveryService.cs` | done: 18a340b580 (bottom z11) |
| `server/Application/Services/ChannelOutboundTerminalTranscript.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/ChannelReplyDispatcher.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/CheckCompactionContinuationService.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/CommitRecoveryObligations.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/ContextCompactionService.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/CostTrackingService.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/DecisionCardNotifier.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/DelegateBindRefusalRecovery.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/DelegateCheckProbe.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/DelegationCapabilityService.cs` | done: dd16fcef22 (bottom z10) |
| `server/Application/Services/DelegationWorktreeService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/DeliverableBundleService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/DesktopLegacyReleasePolicyService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/DiagnosticsBundleService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/DispatchModelAlias.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/EntityArchive.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/ExpectationSnapshotReader.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/ExpectationWatchdogStatusService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/ExternalTrackerSyncService.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/FailedTaskSessionOwnership.cs` | done: c81ef721eb (bottom z09) |
| `server/Application/Services/FeatureStatusService.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/GitHubMonitorService.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HerdrLane.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HerdrLaunchContextResolver.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HerdrStatusCorroborationService.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HomeTaskService.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HostCleanupAttentionService.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/HostStatsAntiphonCounters.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/IncidentPageNotifier.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/LandApproval.cs` | done: 1ce49e61be (bottom z08) |
| `server/Application/Services/LandCompletionFacts.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/LandFailureDiagnostic.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/LandNoteExpirySweepService.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/LandRecoveryWitness.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/LateFailedReportForwarder.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/LlmProviderService.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/MergeHelperOutcome.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/OperatorShutdownCoordinator.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/OrchestratorInstructionsService.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/OrchestratorInstructionsSnapshotBuilder.cs` | done: 04875d09dc (bottom z07) |
| `server/Application/Services/OrchestratorInvestigationSweepService.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/OrchestratorWorkspaceWarningService.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/ParkedMessageSweepService.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PipelineResolution.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PolicyRefreshService.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PoolDelegateRelease.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/ProjectCascade.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/ProviderEndpointSettings.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PublishedBranchDeletionDependents.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PublishedBranchDeletionService.cs` | done: e56b85003b (bottom z06) |
| `server/Application/Services/PublishedCardCompletion.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/QueuedInputWatchdogService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RemoteControlModalWatchService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RemoteControlRecoveryService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RemoteSpillCourier.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RemoteWorkspaceService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RetryScheduler.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/ReviewThreadService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RoutingPinService.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RunAttemptStallDetector.cs` | done: 6b46653a57 (bottom z05) |
| `server/Application/Services/RunnerAlarmCoordinator.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerRetireJob.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerRetireService.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerSlotReconcileJob.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerSlotService.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerSlotService.Custody.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerStateService.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/RunnerWorktreeRetentionService.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/ScheduledDelegates.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/SessionCompactionTracker.cs` | done: 4f06a5c1e8 (bottom z19) |
| `server/Application/Services/SessionContextUsage.cs` | done: 3163a5a6c1 (bottom z04) |
| `server/Application/Services/SessionDeliveryProfile.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/SessionHealthService.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/SessionMessageQueueService.Abandon.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.CheckPublication.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.CodexPointers.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.DialogAdmission.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.DispatchBrief.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.Expectations.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.ResumeReceipt.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionMessageQueueService.Supervision.cs` | claimed: top p9-land (wt-e, ported on wip/card-1729-p9-land, landing) |
| `server/Application/Services/SessionOwnerLookup.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/SessionRunnerCatalogue.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/SessionStateDeletion.cs` | done: b6c16412aa (top d48) |
| `server/Application/Services/SessionTranscriptTraceService.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/SlashCommandCatalogService.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/StaleWorkingTranscriptRecovery.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/StandingBootAttentionProjection.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/StandingBootWatchObservation.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/StandingContinuityState.cs` | done: c46b8021fb (bottom z03) |
| `server/Application/Services/StandingSessionOwnership.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/StandingSpecialistSeatPolicy.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/SubscriptionUsageMonitorService.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskDeadlinePolicy.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskProgressPolicy.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskProviderWaitReader.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskReportTurnSelector.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskSupervisionNoticeService.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskSupervisionNoticeWriter.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TaskWorkspaceContext.cs` | done: b6c16412aa (top d48) |
| `server/Application/Services/TerminalTaskResidue.cs` | done: 3043430049 (bottom z02) |
| `server/Application/Services/TrackerBidirectionalSyncService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/TrackerCardStatePushService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/TrackerTokenResolver.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/TranscriptBindingIncidentService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WatchdogService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WorkflowEngine.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WorkflowTemplateService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WorkspaceUseAdmission.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WorktreeHealthService.cs` | done: ef2014d510 (bottom z01) |
| `server/Application/Services/WorktreeRemovalEvidence.cs` | done: b6c16412aa (top d48) |
| `server/Application/Services/WorktreeResidueSweepService.cs` | done: ef2014d510 (bottom z01) |
