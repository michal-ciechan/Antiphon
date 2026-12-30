# CARD-2896 task retention positive controls

Unbound candidate. A separately commissioned SourceLanding task supplies the landed source SHA and owns red, restore and green evidence. Use the isolated PostgreSQL fixture and the exact method filter `/*/*/CompletionNoteRetentionTests/Only_trees_reachable_from_retained_tasks_survive` in `tests/Antiphon.Server.DataRetention.Tests`. Verify the named argument's assertion failure and the restored four-case green result for each control.

| ID | Variant | Expected red |
|---|---|---|
| PC-1 | Omit the ReviewSubjectTaskId branch from the reference projection. | `review` selects the 181-day subject instead of previewing zero old trees. |
| PC-2 | Admit only one step of protection from independently retained roots. | `chain` selects an old subject reachable through an old intermediate owner. |
| PC-3 | Make every incoming relation seed protection, even without a retained root. | `circle` retains the unanchored cycle and fails the preview count. |
| PC-4 | Restrict projected AgentTasks owners to terminal tasks. | `reopened` loses the subject of a committed reopened Review. |
| PC-5 | Omit the active StageOutcomes projection. | The legacy Review method previews two eligible subjects instead of one. |
| PC-6 | Remove the supersession filter from the StageOutcomes projection. | The legacy Review method previews zero eligible subjects and retains superseded history. |
| PC-7 | Omit the stored Review report reference projection. | The stored-report method previews two expired subjects instead of one. |

For PC-5 and PC-6 use the exact method filter `/*/*/CompletionNoteRetentionTests/A_retained_legacy_review_keeps_its_persisted_landing_subject` in the same project. For PC-7 use `/*/*/CompletionNoteRetentionTests/A_recoverable_stored_review_report_keeps_only_its_authorized_subject`. Keep restore and green receipts per control. A build, discovery or fixture error does not witness a failing retention decision.
