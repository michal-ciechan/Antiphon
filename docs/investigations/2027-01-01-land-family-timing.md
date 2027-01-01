# Timing of the land family in the release run 7d82fd30

Windows desktop, 2026-12-31 to 2027-01-01, commit ca59dbae43. One test project at a time. Inside a project several cases overlap: sum of cases divided by host time is 2.4 (landcleanup), 2.8 (landprotocol), 2.8 (landpublication), 0.9 (landdelivery).
Seconds are the durations in the TRX files. First start and last end are UTC.

## server-landcleanup-all

Host 23:49:11 to 00:05:48, 429 cases, sum of cases 2384 s.

| Class | Cases | Seconds | First start | Last end |
|---|---:|---:|---|---|
| AgentTaskLandRemovalMatrixTests | 52 | 536.9 | 00:01:06 | 00:05:37 |
| AgentTaskWorktreeLockOutcomeTests | 21 | 301.6 | 23:51:04 | 23:56:06 |
| AgentTaskLandHalfResetTests | 61 | 271.5 | 23:54:18 | 23:56:38 |
| AgentTaskLandPersistenceFailureTests | 52 | 237.8 | 23:57:00 | 23:58:59 |
| AgentTaskLandCleanupSafetyTests | 44 | 214.0 | 23:52:31 | 23:54:18 |
| AgentTaskLandCheckpointMatrixTests | 41 | 184.9 | 23:50:54 | 23:52:31 |
| AgentTaskLandBareRepositoryCleanupTests | 15 | 128.0 | 23:49:53 | 23:51:02 |
| AgentTaskLandRefusedRetryTests | 16 | 114.0 | 23:58:59 | 23:59:57 |
| AgentTaskLandAdoptionConcurrencyTests | 7 | 73.0 | 23:49:18 | 23:49:56 |
| AgentTaskLandNestedRepositoryCleanupTests | 8 | 53.7 | 23:56:29 | 23:57:01 |
| AgentTaskLandRemoteSourceRetentionDTests | 8 | 52.0 | 23:50:12 | 23:51:04 |
| AgentTaskLandRemoteSourceRetentionCTests | 8 | 41.6 | 00:00:46 | 00:01:09 |
| AgentTaskLandHalfResetWindowsTests | 4 | 38.9 | 23:49:18 | 23:49:56 |
| AgentTaskLandRemoteSourceRetentionBTests | 8 | 35.4 | 00:00:28 | 00:00:48 |
| AgentTaskLandRegistrationSafetyTests | 7 | 33.0 | 23:59:56 | 00:00:15 |
| AgentTaskLandRemoteSourceRetentionATests | 8 | 32.6 | 00:00:11 | 00:00:30 |
| LandRefRetentionTests | 39 | 15.7 | 00:05:36 | 00:05:45 |
| AgentTaskLandRegistrationSafetyWindowsTests | 4 | 15.5 | 23:49:56 | 23:50:12 |
| LandingTransactionTests | 2 | 3.3 | 23:49:18 | 23:49:21 |
| AbandonedLandingReconcilerTests | 11 | 0.2 | 23:49:18 | 23:49:18 |
| LandRecoveryWitnessUnitTests | 13 | 0.0 | 23:49:18 | 23:49:18 |

| Seconds | Class | Case |
|---:|---|---|
| 23.0 | AgentTaskLandRemoteSourceRetentionDTests | C448_V21_RefusalNeverDeletesRemoteSource(V34) |
| 19.4 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, detach) |
| 18.9 | AgentTaskWorktreeLockOutcomeTests | C443_EligibleRecipientGetsUnlandedSiblingWarning(True, modern) |
| 18.5 | AgentTaskLandHalfResetWindowsTests | C883_BuiltinCrLfRecoveryPreservesRealEdits |
| 18.3 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, switch) |
| 16.3 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, metadata) |
| 16.3 | AgentTaskWorktreeLockOutcomeTests | C443_D9_RecipientGetsSummarizedSiblingsAndDiagnostics(False, modern) |
| 16.3 | AgentTaskWorktreeLockOutcomeTests | C443_D9_RecipientGetsSummarizedSiblingsAndDiagnostics(True, modern) |
| 16.3 | AgentTaskWorktreeLockOutcomeTests | C443_EligibleRecipientGetsUnlandedSiblingWarning(False, modern) |
| 16.2 | AgentTaskWorktreeLockOutcomeTests | C443_D9_RecipientGetsSummarizedSiblingsAndDiagnostics(False, inbox) |
| 16.1 | AgentTaskWorktreeLockOutcomeTests | C443_BusyRecipientGetsOutcomeWhenIdle(True, modern) |
| 16.1 | AgentTaskWorktreeLockOutcomeTests | C443_EligibleRecipientGetsOutcome(True, inbox) |
| 16.1 | AgentTaskWorktreeLockOutcomeTests | C443_D9_RecipientGetsSummarizedSiblingsAndDiagnostics(True, inbox) |
| 16.1 | AgentTaskWorktreeLockOutcomeTests | C443_BusyRecipientGetsUnlandedSiblingWarning(False, inbox) |
| 16.0 | AgentTaskWorktreeLockOutcomeTests | C443_EligibleRecipientGetsUnlandedSiblingWarning(True, inbox) |
| 16.0 | AgentTaskWorktreeLockOutcomeTests | C443_EligibleRecipientGetsUnlandedSiblingWarning(False, inbox) |
| 16.0 | AgentTaskWorktreeLockOutcomeTests | C443_BusyRecipientGetsUnlandedSiblingWarning(False, modern) |
| 15.9 | AgentTaskWorktreeLockOutcomeTests | C443_BusyRecipientGetsUnlandedSiblingWarning(True, modern) |
| 15.9 | AgentTaskWorktreeLockOutcomeTests | C443_BusyRecipientGetsUnlandedSiblingWarning(True, inbox) |
| 15.6 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, submodule) |
| 15.6 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, bin-private/settings·local·json) |
| 15.0 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, bin-private/settings·local·json) |
| 15.0 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, ·claude/settings·json) |
| 14.2 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, ·antiphon/report·md) |
| 13.9 | AgentTaskLandAdoptionConcurrencyTests | C883_RestartAfterMoveResumesPendingBeforeFreshAdmission |
| 13.7 | AgentTaskLandBareRepositoryCleanupTests | C1211_BareInsideAcceptedNestedRepositoryIsPreserved(True) |
| 13.4 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, registration) |
| 13.4 | AgentTaskLandBareRepositoryCleanupTests | C1211_BareInsideAcceptedNestedRepositoryIsPreserved(False) |
| 13.3 | AgentTaskLandHalfResetTests | C883_CompletedResetIsIdempotent |
| 13.2 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, untracked) |
| 13.2 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, advance) |
| 12.9 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, advance) |
| 12.9 | AgentTaskLandRemovalMatrixTests | C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent(branch-moved) |
| 12.9 | AgentTaskLandRemovalMatrixTests | C448_V36_DirectRemovalRequiresEveryAuthorityCoordinate(valid) |
| 12.8 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, registration) |
| 12.8 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(2, unstaged) |
| 12.8 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, metadata) |
| 12.7 | AgentTaskLandRemovalMatrixTests | C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(1, detach) |
| 12.7 | AgentTaskLandAdoptionConcurrencyTests | C883_HistoricalMonitorSaveConflictThenFreshRequestCompletes |
| 12.5 | AgentTaskLandRemovalMatrixTests | C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent(new-checkout) |

## server-landprotocol-all

Host 23:23:36 to 23:37:54, 1147 cases, sum of cases 2377 s.

| Class | Cases | Seconds | First start | Last end |
|---|---:|---:|---|---|
| AgentTaskLandBoundaryTests | 38 | 268.1 | 23:25:12 | 23:27:43 |
| LandNonCodeSkipTests | 126 | 222.7 | 23:30:54 | 23:34:42 |
| AgentTaskLandVerifierTests | 10 | 155.6 | 23:23:48 | 23:30:53 |
| AgentTaskLandBoundaryControlledTests | 102 | 152.0 | 23:26:23 | 23:28:15 |
| AgentTaskLandApprovalRecoveryTests | 74 | 129.1 | 23:24:48 | 23:26:08 |
| LandWarmArtifactsTests | 35 | 120.9 | 23:35:39 | 23:37:39 |
| AgentTaskLandTargetRaceTests | 11 | 115.9 | 23:29:57 | 23:31:02 |
| AgentTaskLandAdmissionTests | 8 | 108.9 | 23:23:48 | 23:24:56 |
| AgentTaskLandPreparationIdentityTests | 16 | 101.9 | 23:29:02 | 23:30:05 |
| AgentTaskLandSourceFreshnessRealGitTests | 8 | 100.3 | 23:28:47 | 23:30:29 |
| AgentTaskLandIndexLockTests | 14 | 89.0 | 23:27:10 | 23:28:47 |
| AgentTaskLandAdmissionControlledTests | 24 | 81.9 | 23:23:48 | 23:24:48 |
| AgentTaskLandConcurrencyTests | 14 | 79.7 | 23:27:39 | 23:28:26 |
| AgentTaskLandSourceFreshnessTests | 50 | 76.0 | 23:29:21 | 23:30:23 |
| LandVerificationLeaseWindowTests | 7 | 56.4 | 23:34:42 | 23:35:39 |
| LandReplacementApprovalTests | 5 | 56.2 | 23:31:00 | 23:31:37 |
| AgentTaskLandBuildWorktreeTests | 6 | 55.7 | 23:25:06 | 23:27:10 |
| StartRefAvailabilityTests | 14 | 48.6 | 23:31:43 | 23:32:11 |
| AgentTaskLandIdentityMatrixTests | 13 | 46.2 | 23:28:24 | 23:28:54 |
| LandingSourceFreshnessTests | 23 | 45.4 | 23:32:17 | 23:32:44 |
| AgentTaskLandConcurrencyControlledTests | 22 | 39.6 | 23:28:15 | 23:28:43 |
| LandingRemovalPolicyControlTests | 146 | 33.8 | 23:31:06 | 23:31:33 |
| AgentTaskLandSourcePersistenceTests | 35 | 29.1 | 23:30:23 | 23:30:48 |
| LandingProtocolGuardTests | 18 | 23.8 | 23:30:49 | 23:31:06 |
| LandRequestWriteDiagnosticTests | 14 | 22.0 | 23:31:25 | 23:31:43 |
| AgentTaskLandFailureDiagnosticTests | 26 | 20.6 | 23:28:43 | 23:29:00 |
| AgentTaskLandLocalContainmentTests | 2 | 17.2 | 23:28:53 | 23:29:02 |
| LandingGitBatchingTests | 6 | 16.1 | 23:32:09 | 23:32:19 |
| AgentTaskLandApprovalRequestTests | 26 | 16.0 | 23:26:08 | 23:26:23 |
| AgentTaskLandRequestTests | 32 | 14.3 | 23:29:08 | 23:29:21 |
| AgentTaskLandIndexLockControlledTests | 6 | 10.8 | 23:29:00 | 23:29:08 |
| LandVerificationWindowNativeTests | 3 | 9.1 | 23:37:39 | 23:37:49 |
| SettlementSyncDebtLandingTests | 1 | 5.8 | 23:31:43 | 23:31:48 |
| ControlledLandingRemovalReadTests | 2 | 2.7 | 23:32:38 | 23:32:40 |
| ControlledLandingGitTests | 60 | 2.6 | 23:31:33 | 23:31:35 |
| LandVerificationWindowTests | 2 | 1.5 | 23:37:49 | 23:37:50 |
| LandVerificationBuildSlotTests | 15 | 0.7 | 23:30:48 | 23:30:49 |
| LandingProtocolGuardUnitTests | 5 | 0.3 | 23:31:06 | 23:31:06 |
| AgentTaskLandingStateTests | 84 | 0.2 | 23:30:48 | 23:30:48 |
| LandVerifyFolderReleaseTests | 8 | 0.1 | 23:30:49 | 23:30:49 |
| LandApprovalUnitTests | 6 | 0.1 | 23:30:48 | 23:30:48 |
| LandVerificationFailureTests | 2 | 0.0 | 23:30:49 | 23:30:49 |
| LandBuildTargetTests | 7 | 0.0 | 23:30:48 | 23:30:48 |
| SourceLandingAdmissionTests | 5 | 0.0 | 23:31:06 | 23:31:06 |
| LandConflictFileSummaryTests | 9 | 0.0 | 23:30:48 | 23:30:48 |
| MergeHelperOutcomeUnitTests | 5 | 0.0 | 23:31:06 | 23:31:06 |
| AgentTaskLandSourceResolverUnitTests | 2 | 0.0 | 23:30:47 | 23:30:48 |

| Seconds | Class | Case |
|---:|---|---|
| 77.0 | AgentTaskLandVerifierTests | C448_V34_RealTUnitSelectionRequiresExecutedPassingTests(DoesNotExist, False) |
| 58.4 | AgentTaskLandSourceFreshnessRealGitTests | C488_DetachedFollowUpPublishesReviewedFix |
| 40.4 | AgentTaskLandVerifierTests | C448_V34_RealTUnitSelectionRequiresExecutedPassingTests(SelectedFailure, False) |
| 27.0 | AgentTaskLandTargetRaceTests | C711_BudgetSpentRefusesAndNewRequestLands(2) |
| 20.9 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(follow-up, CleanupRetry, dispatch-first) |
| 20.4 | LandNonCodeSkipTests | C1409_NormaliserAndItemOperationTablesHaveWitnesses |
| 20.3 | LandNonCodeSkipTests | C1380_DocsOnlyRebasedLandRecordsNonCodeSkip |
| 19.8 | AgentTaskLandApprovalRecoveryTests | C494_GuardsAreScopedToTheirOwnOperation(invalid-first) |
| 19.1 | AgentTaskLandVerifierTests | C448_V34_RealTUnitSelectionRequiresExecutedPassingTests(SelectedPass, True) |
| 19.0 | LandVerificationLeaseWindowTests | C1388_LandWorktreeHeadChangeRefusesResume |
| 18.7 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(shared, ResumePublication, dispatch-first) |
| 18.4 | AgentTaskLandApprovalRecoveryTests | C494_GuardsAreScopedToTheirOwnOperation(valid-first) |
| 17.9 | AgentTaskLandAdmissionControlledTests | C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther(shared, CleanupRetry, dispatch-first) |
| 17.9 | AgentTaskLandAdmissionControlledTests | C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther(follow-up, CleanupRetry, dispatch-before-acquire) |
| 15.6 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(follow-up, ResumePublication, dispatch-before-acquire) |
| 15.2 | AgentTaskLandTargetRaceTests | C711_PreObservationRaceLandsInOneRequest |
| 15.0 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(shared, CleanupRetry, land-first) |
| 14.0 | LandReplacementApprovalTests | ReplacementAfterSourceRewriteUsesNewReview |
| 13.6 | LandingSourceFreshnessTests | C488_ObservationRaceMatrix |
| 13.4 | AgentTaskLandBoundaryTests | C448_V11_TargetSequencerBlocksPreparation(MERGE_HEAD) |
| 13.1 | AgentTaskLandTargetRaceTests | C711_BudgetSpentRefusesAndNewRequestLands(0) |
| 12.9 | AgentTaskLandBoundaryTests | C448_V10_EachAcknowledgedBoundaryRechecksSource(PushStarted, untracked, False) |
| 12.5 | AgentTaskLandTargetRaceTests | C711_PushWindowRaceLandsInOneRequest |
| 12.4 | AgentTaskLandBuildWorktreeTests | A_second_land_of_the_same_change_rewrites_nothing |
| 12.3 | AgentTaskLandTargetRaceTests | C711_CrashResumeAfterRaceRetries |
| 12.3 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(follow-up, Fresh, dispatch-first) |
| 12.2 | AgentTaskLandBoundaryControlledTests | C2605_SelectsOnlyCurrentFirstParentPair |
| 12.2 | AgentTaskLandBuildWorktreeTests | A_lock_met_while_the_land_worktree_moves_keeps_the_candidate_and_the_resume_cleans_up |
| 11.9 | AgentTaskLandIndexLockTests | Lock_created_during_rebase_is_reported_held_and_same_sha_repost_lands |
| 11.8 | AgentTaskLandIndexLockTests | C1536_PublishedRetryPreservesIndexLockHolds(land, False) |
| 11.7 | LandReplacementApprovalTests | ExplicitCallerReplacementDoesNotInheritReview |
| 11.2 | LandReplacementApprovalTests | ReplacementAtSameShaUsesNewReview |
| 11.1 | AgentTaskLandBoundaryTests | C448_V10_EachAcknowledgedBoundaryRechecksSource(BeforePushIntent, staged, False) |
| 11.0 | AgentTaskLandPreparationIdentityTests | C448_V15_ChangedVerifiedPreparationCanOpenAFreshExplicitOperation(target) |
| 10.9 | AgentTaskLandAdmissionTests | C448_V14_RealDispatchAdmissionAndEveryLandModeExcludeEachOther(shared, Fresh, land-first) |
| 10.8 | AgentTaskLandPreparationIdentityTests | C448_V15_ChangedVerifiedPreparationCanOpenAFreshExplicitOperation(source) |
| 10.8 | LandWarmArtifactsTests | C1380_WarmPathIsReusedAcrossTwoRebasedLands |
| 10.5 | LandReplacementApprovalTests | OwnerReviewedRecoveryBindsCurrentApproval |
| 10.5 | AgentTaskLandSourceFreshnessTests | C488_LocalIdentityBoundaryMatrix |
| 10.4 | AgentTaskLandBuildWorktreeTests | A_file_left_by_a_killed_build_is_gone_before_the_same_commit_builds_again |

## server-landpublication-all

Host 23:37:59 to 23:49:04, 341 cases, sum of cases 1842 s.

| Class | Cases | Seconds | First start | Last end |
|---|---:|---:|---|---|
| AgentTaskLandPublicationTests | 86 | 397.6 | 23:41:12 | 23:44:35 |
| AgentTaskLandRecoveryTests | 22 | 317.3 | 23:40:35 | 23:45:53 |
| AgentTaskLandActiveSourceClaimTests | 16 | 220.4 | 23:38:06 | 23:39:58 |
| RepairSourceSettlementTests | 36 | 175.1 | 23:47:10 | 23:48:40 |
| AgentTaskLandAdoptionTests | 32 | 154.6 | 23:39:54 | 23:41:15 |
| RepairSourceDispatchTests | 41 | 142.7 | 23:45:31 | 23:46:44 |
| AgentTaskLandStageOutcomeTests | 16 | 104.5 | 23:44:30 | 23:45:26 |
| AgentTaskLandNotificationRecoveryTests | 49 | 90.6 | 23:39:05 | 23:40:35 |
| AgentTaskLandCheckpointWorkerTests | 2 | 59.0 | 23:38:06 | 23:39:05 |
| LandIndexCustodyTests | 10 | 44.0 | 23:45:53 | 23:46:37 |
| StartRefRepairAdoptionTests | 8 | 36.8 | 23:48:39 | 23:49:01 |
| RepairSourceLandRefusalTests | 6 | 31.8 | 23:46:42 | 23:46:59 |
| RepairSourceRecoveryLandingTests | 4 | 26.0 | 23:46:59 | 23:47:14 |
| AgentTaskLandTargetRaceFakeTests | 6 | 22.9 | 23:38:06 | 23:38:29 |
| LandDispatchHandoffTests | 1 | 7.9 | 23:45:23 | 23:45:31 |
| LandRestartReplayTests | 1 | 6.5 | 23:45:26 | 23:45:33 |
| WorkerModeTests | 5 | 4.8 | 23:46:37 | 23:46:41 |

| Seconds | Class | Case |
|---:|---|---|
| 40.4 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C03) |
| 38.1 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C05) |
| 35.5 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C17) |
| 34.4 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C16) |
| 34.3 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C12) |
| 34.0 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C09) |
| 33.9 | AgentTaskLandRecoveryTests | C448_V15_RealWorkerDeathRecoversDurableBoundaries(C14) |
| 33.8 | AgentTaskLandCheckpointWorkerTests | C665_WorkerDeathKeepsRecordedTreeAcrossActualRegistrationDrop(False) |
| 25.3 | AgentTaskLandCheckpointWorkerTests | C665_WorkerDeathKeepsRecordedTreeAcrossActualRegistrationDrop(True) |
| 24.5 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(CleanupRetry, alias, merge-helper) |
| 21.3 | AgentTaskLandNotificationRecoveryTests | C488_ApprovalReceiptQueueKeyRequired |
| 20.8 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(ResumePublication, alias, merge-helper) |
| 16.4 | LandIndexCustodyTests | Restart_joins_the_interrupted_driver_tree |
| 16.3 | LandIndexCustodyTests | Restart_after_gate_exit_joins_the_blocked_driver_before_admission |
| 16.2 | AgentTaskLandNotificationRecoveryTests | C467_V10_BootScanFairnessAndClearedPending |
| 15.8 | AgentTaskLandAdoptionTests | C2605_AdoptsFailedTargetHelper |
| 15.5 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(CleanupRetry, alias, follow-up) |
| 14.7 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(CleanupRetry, canonical, merge-helper) |
| 13.9 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(Fresh, alias, merge-helper) |
| 13.4 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(ResumePublication, alias, follow-up) |
| 13.1 | AgentTaskLandAdoptionTests | C2605_RefusesUnrelatedHelperBeforeOwnerWrite |
| 13.0 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(Fresh, alias, follow-up) |
| 12.8 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(Fresh, canonical, follow-up) |
| 12.8 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(ResumePublication, canonical, follow-up) |
| 12.7 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(ResumePublication, canonical, merge-helper) |
| 12.4 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(Fresh, canonical, merge-helper) |
| 12.3 | AgentTaskLandStageOutcomeTests | land_is_silent_when_the_sibling_was_landed_first |
| 11.7 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(CleanupRetry, canonical, follow-up) |
| 11.6 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(AlreadyPresent, alias, follow-up) |
| 10.8 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(AlreadyPresent, canonical, merge-helper) |
| 10.4 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(AlreadyPresent, alias, merge-helper) |
| 10.3 | RepairSourceRecoveryLandingTests | C603_FailedOwnerLandsReviewedRepairedTip |
| 9.9 | AgentTaskLandStageOutcomeTests | C508_RebasedSiblingMarkerMatrix_MixedSiblingKeepsMarker |
| 9.7 | AgentTaskLandAdoptionTests | C753_InterruptedLocalAdvanceResumesOnlyPinnedOldCheckout |
| 9.6 | AgentTaskLandActiveSourceClaimTests | C448_V29_ActiveSourceClaimHoldsEveryMode(AlreadyPresent, canonical, follow-up) |
| 9.6 | AgentTaskLandAdoptionTests | C753_ReviewedRepairAdoptionObeysLocalCasAndRemoteLease(success) |
| 9.4 | AgentTaskLandPublicationTests | C665_CleanupDetailSurvivesNotificationRecoveryAndCompleteCallerPrompt(retained, False, queue-inserted, canonical_checkout_changed) |
| 9.2 | RepairSourceDispatchTests | C1115_MovedPrimaryRemoteRequiresPresentBaseline(True) |
| 9.0 | RepairSourceDispatchTests | C1115_MovedRepairRemoteRequiresPresentBaseline(False) |
| 8.8 | AgentTaskLandStageOutcomeTests | C508_RebasedSiblingMarkerMatrix_AllMinusSiblingIsSilent |

## server-landdelivery-all

Host 23:17:36 to 23:23:29, 399 cases, sum of cases 327 s.

| Class | Cases | Seconds | First start | Last end |
|---|---:|---:|---|---|
| AgentTaskLandReceiptPointerTests | 47 | 54.9 | 23:20:48 | 23:21:43 |
| LandRefusalDeliveryWitnessTests | 24 | 51.7 | 23:18:07 | 23:19:24 |
| AgentTaskLandHoldVisibilityTests | 19 | 40.6 | 23:19:36 | 23:20:17 |
| AgentTaskLandReceiptWatermarkSafetyTests | 18 | 34.9 | 23:21:58 | 23:22:33 |
| AgentTaskLandReceiptWatermarkTests | 36 | 25.3 | 23:22:33 | 23:22:58 |
| AgentTaskLandDispatchYieldTests | 10 | 16.6 | 23:18:39 | 23:19:08 |
| AgentTaskLandReceiptTests | 42 | 15.0 | 23:21:43 | 23:21:58 |
| AgentTaskLandSweepTests | 36 | 12.2 | 23:22:58 | 23:23:10 |
| C0747LandReceiptReplayTests | 18 | 10.8 | 23:23:11 | 23:23:22 |
| AgentTaskLandNotificationPersistenceTests | 11 | 10.1 | 23:20:27 | 23:20:37 |
| AgentTaskLandMonitoringTests | 26 | 9.5 | 23:20:17 | 23:20:27 |
| AgentTaskLandEnqueueTests | 6 | 9.0 | 23:19:09 | 23:19:29 |
| AgentTaskLandNotificationRescanTests | 1 | 8.3 | 23:17:59 | 23:18:07 |
| AgentTaskLandQueuedReceiptTests | 22 | 7.4 | 23:20:41 | 23:20:48 |
| AgentTaskLandHeldNotificationTests | 11 | 7.2 | 23:19:29 | 23:19:36 |
| AgentTaskLandQueueAgingTests | 9 | 3.9 | 23:20:37 | 23:20:41 |
| LandNotificationRescanStampTests | 1 | 2.8 | 23:23:22 | 23:23:25 |
| AgentTaskLandNotificationParkFollowUpTests | 6 | 2.6 | 23:17:48 | 23:18:21 |
| AgentTaskLandApprovalPersistenceTests | 10 | 2.6 | 23:18:11 | 23:18:31 |
| AgentTaskLandingPersistenceTests | 3 | 0.8 | 23:23:11 | 23:23:11 |
| AgentTaskLandNotificationReconcileLoadTests | 4 | 0.8 | 23:17:49 | 23:18:16 |
| LandFailureDiagnosticTests | 13 | 0.2 | 23:23:22 | 23:23:22 |
| LandCompletionFactsUnitTests | 5 | 0.0 | 23:23:22 | 23:23:22 |
| AgentTaskLandQueueVisibilityTests | 5 | 0.0 | 23:20:41 | 23:20:41 |
| AgentTaskLandVerificationEvidenceTests | 9 | 0.0 | 23:23:11 | 23:23:11 |
| LandFailureDiagnosticUnitTests | 3 | 0.0 | 23:23:22 | 23:23:22 |
| AgentTaskLandMonitoringUnitTests | 4 | 0.0 | 23:20:27 | 23:20:27 |

| Seconds | Class | Case |
|---:|---|---|
| 8.3 | AgentTaskLandNotificationRescanTests | C1769_BoundRescanOfAwaitingReceiptNotes |
| 8.0 | LandRefusalDeliveryWitnessTests | C1196_False_receipt_evidence_keeps_the_refusal_open(wrong-session) |
| 7.9 | LandRefusalDeliveryWitnessTests | C1196_False_receipt_evidence_keeps_the_refusal_open(sent-without-prompt) |
| 7.8 | AgentTaskLandReceiptWatermarkSafetyTests | C1121_BusyOrCrashedDestinationRecoversThroughQueueAndRunnerPull(proof-before-crash-then-resumed) |
| 7.5 | AgentTaskLandReceiptWatermarkSafetyTests | C1121_BusyOrCrashedDestinationRecoversThroughQueueAndRunnerPull(crashed-after-typing-then-resumed) |
| 5.8 | AgentTaskLandReceiptWatermarkSafetyTests | C1121_BusyOrCrashedDestinationRecoversThroughQueueAndRunnerPull(busy-turn-end-and-prompt-only-via-runner-pull) |
| 5.0 | AgentTaskLandDispatchYieldTests | C672_no_yield_when_disabled_or_waiting_on_another_repository(other-repository) |
| 4.2 | AgentTaskLandReceiptPointerTests | C2887_A_late_record_after_Fresh_does_not_type_the_note_twice |
| 4.1 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(lease, Blocked) |
| 3.9 | LandRefusalDeliveryWitnessTests | C1196_Eligible_recipient_receipt_resolves_older_refusal(immediate) |
| 3.9 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(changing-writer, Blocked) |
| 3.9 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(unrelated, Blocked) |
| 3.7 | AgentTaskLandDispatchYieldTests | C672_no_yield_when_disabled_or_waiting_on_another_repository(disabled) |
| 3.7 | AgentTaskLandDispatchYieldTests | C672_admission_ends_an_exhausted_yield_budget_so_a_retry_yields_again |
| 3.7 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(shared, Blocked) |
| 3.7 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(source, Blocked) |
| 3.6 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(inaccessible, Blocked) |
| 3.6 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(shared-alias, Blocked) |
| 3.6 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(shared, Dispatched) |
| 3.5 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(shared, Working) |
| 3.4 | AgentTaskLandHoldVisibilityTests | C467_V03_RealWriterLeaseAndEpisodeMatrix(source-alias, Blocked) |
| 3.3 | AgentTaskLandNotificationPersistenceTests | C467_V07_ConcurrentSettlementAndExplicitCleanup |
| 2.9 | AgentTaskLandReceiptWatermarkTests | C1121_RealQueueDeliveryIsNeverHiddenByTheCache(running-destination-real-delivery) |
| 2.8 | LandNotificationRescanStampTests | Stamp_is_the_newest_prompt_and_reads_one_entry_per_kind |
| 2.8 | AgentTaskLandReceiptWatermarkSafetyTests | C1121_RacingCommitCannotPublishOrReuseStaleMiss(writer-holds-gate-during-reuse-observation) |
| 2.1 | LandRefusalDeliveryWitnessTests | C1196_Pretyping_transport_failure_recovers_the_same_row |
| 2.1 | LandRefusalDeliveryWitnessTests | C1196_Enqueue_failure_recovers_the_same_obligation(before-enqueue) |
| 1.9 | LandRefusalDeliveryWitnessTests | C1196_Enqueue_failure_recovers_the_same_obligation(queue-save) |
| 1.9 | AgentTaskLandNotificationPersistenceTests | C467_V05_OutcomeObligationMatrix(already-present) |
| 1.8 | AgentTaskLandEnqueueTests | C641_Conflict_enqueues_and_reaches_a_busy_caller_after_turn_end |
| 1.7 | LandRefusalDeliveryWitnessTests | C1196_Lost_wakeup_is_recovered_by_the_stranded_queue(busy) |
| 1.7 | LandRefusalDeliveryWitnessTests | C1196_Eligible_recipient_receipt_resolves_older_refusal(restart-after-terminal) |
| 1.7 | LandRefusalDeliveryWitnessTests | C1196_Lost_wakeup_is_recovered_by_the_stranded_queue(eligible) |
| 1.7 | AgentTaskLandNotificationParkFollowUpTests | C1773_BackoffDoublesAndCapsAtFiveMinutes |
| 1.7 | LandRefusalDeliveryWitnessTests | C1196_Busy_recipient_waits_for_turn_end_before_resolution |
| 1.6 | AgentTaskLandEnqueueTests | C641_Recovered_commit_and_lost_insert_ack_use_one_notification_and_queue_row(queue-inserted) |
| 1.6 | AgentTaskLandReceiptWatermarkSafetyTests | C1121_ReconcilePinsStatementAndRowBudgets(two-kind-1506) |
| 1.6 | AgentTaskLandEnqueueTests | C641_Outcome_enqueues_and_reaches_an_idle_caller_while_lease_is_busy |
| 1.6 | LandRefusalDeliveryWitnessTests | C1196_Crash_after_queue_insert_recovers_the_existing_key |
| 1.6 | LandRefusalDeliveryWitnessTests | C1196_Recovery_link_requires_matching_destination_and_digest(missing-digest) |
