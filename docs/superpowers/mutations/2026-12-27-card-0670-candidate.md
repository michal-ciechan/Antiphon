# CARD-0670 unbound controls

For a caller-commissioned SourceLanding Mutation only. Use the exact method in `ReportedWorktreeReleaseTests` for each variant. Require a baseline pass, the named assertion failure, restoration and a fresh pass for each. The brief supplied no numbered controls.

| Candidate | Method | Defect and expected observation |
|---|---|---|
| PC-1a | Review_waits_for_retention_then_preview_and_dry_tick_leave_both_refs_and_checkout_intact | Ignore the configured 13-hour threshold. The last microsecond loses its settling hold. |
| PC-1b | Review_waits_for_retention_then_preview_and_dry_tick_leave_both_refs_and_checkout_intact | Treat a preview as executing. The preview loses would_release or the directory changes. |
| PC-1c | Review_waits_for_retention_then_preview_and_dry_tick_leave_both_refs_and_checkout_intact | Delete the local branch after successful guarded removal. The saved branch result or ref changes. |
| PC-2a–f | Only_the_reported_finished_unleased_owner_without_a_live_session_or_continuation_goes | Independently admit Working, a blank result, a live session, an unreleased slot, an underage task or an open follow-up. Each loses its own hold or reaches Git. |
| PC-3 | Continuation_queued_after_filing_blocks_the_guarded_removal | Ignore the link at claim. The folder disappears. |
| PC-4 | Interrupted_completion_replays_the_journal_without_removing_the_branch | Require branch deletion in the completion replay. The same attempt cannot finish on restart. |
| PC-5 | Ten_inspections_exhaust_the_batch_even_when_all_are_held | Allow an eleventh inspection. The over-cap row disappears. |
| PC-6 | Repeated_dirty_and_unpublished_checks_log_the_reason_once_per_folder | Log every due hold. Two entries appear for an unchanged folder. |
