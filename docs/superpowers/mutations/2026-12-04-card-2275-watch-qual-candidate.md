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
