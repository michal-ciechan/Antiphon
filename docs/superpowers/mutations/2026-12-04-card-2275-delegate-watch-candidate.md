# CARD-2275 round 2 candidate controls

The method-scoped controls are pending for SourceLanding Mutation.

| Control | Compiling change | Exact treenode filter | Expected red |
|---|---|---|---|
| PC-1/a | In the authenticated watch endpoint, use the caller's session ID on the original detail read. | `/*/*/DelegateWatchDeliveryTests/Watch_admission_preserves_the_complete_report_until_the_parent_receives_it` | The parent's report receipt becomes non-null during the refused watch. |
| PC-2/a | In the CLI snapshot parser, accept verdict fields when the report attempt differs from the task attempt. | `/*/*/DelegateWatchScriptTests/Failed_retry_omits_the_previous_attempts_terminal_facts` | The failed retry publishes the previous Land handoff. |
| PC-2/b | In the watch projection, give the failed retry the previous report fields and label them with the retry's attempt. | `/*/*/DelegateWatchDeliveryTests/Watch_prints_the_reported_handoff_then_refuses_to_reuse_it_after_a_failed_retry` | The actual retry publishes the previous Land handoff and marked classification. |
| PC-3/a | Skip the regular-file check for the ID path alone. | `/*/*/DelegateWatchScriptTests/Refuses_a_fifo_while_its_writer_is_still_open` | The ID case blocks while the FIFO writer is open. |
| PC-3/b | Skip the regular-file check for the state path alone. | `/*/*/DelegateWatchScriptTests/Refuses_a_fifo_while_its_writer_is_still_open` | The state case blocks while the FIFO writer is open. |
