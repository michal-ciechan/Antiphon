# CARD-2338 S2 unbound reviewer-count controls

Original Code task and landing owner `f66cd34c-61bf-4f20-be62-d9cd7cd4c10e`.
Design [CARD-2338 remainder plan](../plans/2026-12-12-card-2338-remainder-plan.md).
Each control is pending for method-scoped SourceLanding Mutation.

| Guard / PC | Exact filter | Defect site | Decisive assertion |
|---|---|---|---|
| G-5 / PC-5 | `/*/*/ReviewLayerReviewerCountTests/C2338_Reviewer_counts_refuse_out_of_range_fraction_and_duplicates` | In `ReviewBundleModels.ReadReviewerCounts`, admit the value four through the parse bound. Keep the downstream fan-out ceiling in place. | The `deep: 4` case keeps the inherited two delivered keys and includes the rejected value in the problem. The zero, fractional, case duplicate, alias duplicate and unknown-tier cases remain controls in the selected method. |
| G-6 / PC-6 | `/*/*/ReviewLayerReviewerCountTests/C2338_Downstream_count_cannot_reduce_the_upstream_minimum` | In `ReviewBundleModels.Resolve`, assign the current layer's count even when it is lower than the recorded count. | The recording runner receives `check-main` and `check-main-replica-2`, both on `deep`, when the downstream count is one. |
| G-7 / PC-7 | `/*/*/ReviewLayerReviewerCountTests/C2338_Replica_keys_stay_distinct_across_resume` | In `ReviewReviewSteps.FanOutAsync`, use `group.SettingsGroupKey` as the reviewer request's group identity. | Exactly two original child IDs survive the resumed walk and the recording runner sees the first and replica keys on their respective requests. |
| G-50 / PC-50 | `/*/*/ReviewLayerReviewerCountTests/C2338_Queued_reviewer_replicas_reach_their_recipients` | In `DelegationReviewAgentRunner.RunAsync`, use `request.SettingsGroupKey` when calculating the expected task ID. | The `busy`, `already-eligible` and `task-committed-before-handle` variants each require two distinct persisted task IDs and one full recipient prompt per task. Task creation independently derives the ID from the bound pack coordinates. |

The application witnesses are in `tests/Antiphon.Tests/Review/ReviewLayerReviewerCountTests.cs`.
The PTY variants are in `tests/Antiphon.Tests/Review/ReviewLayerReviewerCountTests.Delivery.cs`.
Record the exact defect diff and independent assertion evidence at the landed source.
