# Queue delivery controls for CARD-2886, CARD-2884 and CARD-2887

Unbound candidates for [the queue plan](../plans/2026-12-30-card-2886-queue.md).
The caller commissions SourceLanding Mutation. Each variant needs a method-scoped red result at the indicated assertion, restoration and green on that same method.

| ID | Change | Method and expected failure |
|---|---|---|
| PC-1a | Reuse the refunded head id | C2880MovedSpillTests/C2886_Refunded_pointer_keeps_its_text_and_the_batch_gets_the_originals names the original path |
| PC-1b | Leave the tail pointer in the composed text | C2880MovedSpillTests/C2886_Refunded_pointer_keeps_its_text_and_the_batch_gets_the_originals finds the wrong held bytes |
| PC-2 | Permit recursive held text | C2880MovedSpillTests/C2886_Self_reference_is_visible_and_never_submitted observes input |
| PC-3a | Ignore the initial write deadline | C2880MovedSpillTests/C2886_A_stalled_disk_releases_the_queue_and_keeps_the_source finds a submission or no timely release |
| PC-3b | Omit timed-out messages from attention | C2880MovedSpillTests/C2886_A_stalled_disk_releases_the_queue_and_keeps_the_source misses the reason |
| PC-4a | Scan for the trailing note's raw body | AgentTaskLandReceiptPointerTests/C2884_One_spilled_prompt_proves_each_failure_note misses the prompt sequence |
| PC-4b | Treat the shared wire alone as proof at expiry | AgentTaskLandReceiptPointerTests/C2884_One_spilled_prompt_proves_each_failure_note keeps altered bytes open |
| PC-4c | Ignore a sibling digest change | AgentTaskLandReceiptPointerTests/C2884_One_spilled_prompt_proves_each_failure_note confirms the wrong identity |
| PC-3c | Cancel the write when its wait ends | C2880MovedSpillTests/C2886_A_slow_disk_only_delays_a_message finds no file |
| PC-3d | Do not wake the queue at the end of a late write | C2880MovedSpillTests/C2886_A_slow_disk_only_delays_a_message finds no session |
| PC-3e | Refuse a second write in the folder at once | C2880MovedSpillTests/C2886_Messages_for_one_folder_wait_for_each_other sees it end first |
| PC-5a | Refuse a null baseline for the whole text | AgentTaskLandReceiptPointerTests/C2887_Short_note_is_confirmed_after_Fresh misses the receipt |
| PC-5b | Type the first land note with baseline zero | AgentTaskLandReceiptPointerTests/C2887_A_late_record_after_Fresh_does_not_type_the_note_twice finds the note Pending |
| PC-6 | Compare only the head with the next pointer | C2880MovedSpillTests/C2886_A_typed_batch_names_at_most_one_file finds two files in one text |
