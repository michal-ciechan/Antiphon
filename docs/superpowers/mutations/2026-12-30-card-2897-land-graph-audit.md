# CARD-2897 land graph audit unbound controls

These single-method variants remain pending for SourceLanding Mutation on a bound source pack. Restore after each red and confirm the identical method goes green.

| Variant | Production change | Exact method | Required red |
|---|---|---|---|
| PC-1a | Give pass 2 only the time pass 1 left unused. | `/*/*/LandGraphEvaluationTests/PerPassClocksApproveWhenEachPassUsesItsWholeBudget` | A clean pass 2 cannot complete with no time left. |
| PC-2a | Restore the legacy evaluation failure wording for an elapsed phase. | `/*/*/LandGraphEvaluationTests/PhaseTimeoutStatesElapsedAndBudget` | The timeout verdict is missing. |
| PC-3a | Fall back to a plain recursive directory delete on a recorded canary. | `/*/*/LandGraphEvaluationTests/C2897_RecordedCleanupRemovesReadOnlyFiles` | The read-only copy remains on native Windows. |
| PC-4a | Restore the wrapper's refusal wording for a timed-out audit child. | `/*/*/LandGraphCommandTests/TheLandRefreshHopCapturesTheToolAndBoundsIt` | The wrapper misclassifies the timeout. |
| PC-5a | Omit the resolved parent containment check before preparing a copy directory. | `/*/*/LandGraphEvaluationTests/C1483_TrackedDocsLinkRefusesBeforeWrite` | The copy no longer refuses the external documentation link before writing. |
| PC-6a | Omit the result of the source-versus-canary snapshot comparison. | `/*/*/LandGraphEvaluationTests/C1385_IgnoredItemBesideRealDifferenceRefuses` | The canary's real item difference is missed. |
| PC-7a | Give all probes the first project's owner in the recorder. | `/*/*/LandGraphEvaluationTests/C2897_SeparateProjectsKeepTheirOwnProbeDiagnostics` | The second project's probe is attributed to the first. |
| PC-8a | Accept every completed wait without checking its duration. | `/*/*/LandGraphEvaluationTests/C2897_LateTimerCannotApproveOverduePass` | The late second pass gets approval. |
| PC-8b | Require completion strictly before the budget. | `/*/*/LandGraphEvaluationTests/PerPassClocksApproveWhenEachPassUsesItsWholeBudget` | Exact boundary completion fails. |
| PC-9a | Skip deleting the admitted directory in LandGraphCanaryRemoval.Remove. | `/*/*/LandGraphEvaluationTests/KillDuringPass2LeavesParentListingUnchanged` | The killed evaluator's published copy remains. |
| PC-10a | Relay the killed evaluator's partial output with the gate timeout line. | `/*/*/LandGraphEvaluationTests/C2897_SupervisorTimeoutDiscardsLateApproval` | The verdict includes an approval from a late child. |
