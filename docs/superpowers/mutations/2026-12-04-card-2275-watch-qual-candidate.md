# CARD-2275 S2 qualification follow candidate controls

Each method-scoped control is pending for SourceLanding Mutation.

| Control | Compiling defect | Exact treenode filter | Expected red |
|---|---|---|---|
| PC-1/a | Admit a heartbeat claiming another run. | `/*/*/WatchQualTests/FollowRefusesAHeartbeatFromAnotherRun` | The foreign run no longer exits with a named admission error. |
| PC-2/a | Discard loaded chunk results before starting the first poll. | `/*/*/WatchQualTests/FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines` | The previously passed chunk is shown as pending or the transition is missing. |
| PC-2/b | Emit only the message's first physical line. | `/*/*/WatchQualTests/FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines` | The decoded message differs from the asserted 600-character prefix. |
| PC-2/c | Omit the per-line flush. | `/*/*/WatchQualTests/FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines` | The writer has buffered events after follow exits. |
| PC-2/d | Apply the live poll's minimum TRX age to the startup reconciliation. | `/*/*/WatchQualTests/FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines` | The freshly completed chunk's pending-to-passed transition is omitted. |
| PC-3/a | Compare active elapsed time directly with planned seconds and omit the configured multiplier. | `/*/*/WatchQualTests/FollowReportsStaleHeartbeatAndChunkOverItsConfiguredBudget` | HANG is emitted one poll early. |
| PC-4/a | End the watch on an executor summary before the supervisor settles. | `/*/*/WatchQualTests/FollowWaitsForDurableRunVerdict` | The process exit 7 is lost. |
| PC-4/b | Ignore the invariant-prefix failure reason at terminal classification. | `/*/*/WatchQualTests/FollowReportsInvariantAbortAndStoppedSupervisor` | The invariant run exits through COMPLETED. |
| PC-5/a | Stop emitting periodic heartbeats after a terminal event in never mode. | `/*/*/WatchQualTests/FollowNeverKeepsItsWindowAfterOneTerminalEventAndRejectsForeignState` | The two post-completion heartbeat lines are missing. |
| PC-6/a | Ignore a native terminal timing timeout. | `/*/*/WatchQualTests/FollowReportsTerminalTimingFailures` | The timeout cases lose the `FAIL` line with and without a TRX. |
| PC-6/b | Classify script-failed timing as successful completion. | `/*/*/WatchQualTests/FollowReportsTerminalTimingFailures` | The scripts-all case loses the `FAIL` line. |
| PC-7/a | Accept a failed summary outcome when its counters and rows are green. | `/*/*/WatchQualTests/FollowReportsTrxSummaryFailuresEvenWithPassingRows` | The failed-summary case is persisted as passed. |
| PC-7/b | Ignore the failed counter. | `/*/*/WatchQualTests/FollowReportsTrxSummaryFailuresEvenWithPassingRows` | The nonzero failed-counter case loses the `FAIL` line. |
| PC-7/c | Ignore zero executed tests in a scheduled native chunk. | `/*/*/WatchQualTests/FollowReportsTrxSummaryFailuresEvenWithPassingRows` | The zero-executed case loses the `FAIL` line. |
| PC-7/d | Ignore the error counter. | `/*/*/WatchQualTests/FollowReportsTrxSummaryFailuresEvenWithPassingRows` | The nonzero error-counter case loses the `FAIL` line. |
| PC-8/a | Close every saved comparison at the end of the startup poll, including failed reads. | `/*/*/WatchQualTests/FollowRearmsAfterUnreadableTrxAndFlushesTheSavedTransitionBeforeWritingState` | The recovered chunk's pending-to-passed transition is missing. |
| PC-8/b | Persist the recovered result before flushing its re-arm transition. | `/*/*/WatchQualTests/FollowRearmsAfterUnreadableTrxAndFlushesTheSavedTransitionBeforeWritingState` | The state observed at flush already contains the recovered result. |
| PC-9/a | Admit the log directory using its dispatch schedule as timing evidence. | `/*/*/WatchQualTests/FollowRefusesTheLogDirectoryAsATimingRoot` | The wrong directory is accepted and state is created. |
| PC-10/a | Refuse empty schedules with preparation complete. | `/*/*/WatchQualTests/FollowCompletesAValidEmptyImpactSchedule` | The zero-chunk runs lose their mapped completion verdicts. |
| PC-11/a | Serialize the entire test name in a `TEST` event. | `/*/*/WatchQualTests/FollowBoundsEncodedTestNamesAndLinksToTheFullTrxResult` | The encoded name exceeds 200 characters. |
| PC-11/b | Omit the TRX result locator after truncation. | `/*/*/WatchQualTests/FollowBoundsEncodedTestNamesAndLinksToTheFullTrxResult` | The event lacks the file and result index for the original name. |
