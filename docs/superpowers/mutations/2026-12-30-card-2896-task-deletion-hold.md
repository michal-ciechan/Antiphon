# CARD-2896 task deletion hold, unbound candidates

Code owner `05911771-0b88-459a-ae0c-9de437cb3b40`. All variants await caller-commissioned
SourceLanding Mutation on the published source. Use `tests/Antiphon.Server.DataRetention.Tests`.
For each variant verify the named assertion fails, restore the original bytes and run the
same method green. An error during build or setup is insufficient.

| PC and variant | Deliberate change | Exact method filter | Expected failure |
|---|---|---|---|
| PC-1 type | Restore the 180-day initializer. | `/*/*/DataRetentionPolicyTests/C2896_Task_deletion_defaults_to_off` | 180 instead of 0 |
| PC-1 server, example | Set the shipped value to 180 in each file separately. | `/*/*/DataRetentionPolicyTests/C2896_Shipped_task_window_is_zero` | The affected file binds 180. |
| PC-2 sweep | Restore the old type default. | `/*/*/DataRetentionServiceTests/C2896_Default_sweep_and_direct_prune_keep_a_200_day_old_task` | The task disappears. |
| PC-2 preview, direct | Bypass the nonpositive batch guard for preview and for direct prune separately. | `/*/*/DataRetentionServiceTests/C2896_Default_sweep_and_direct_prune_keep_a_200_day_old_task` | Preview sees batches or the task disappears. |
| PC-2 override | Skip batches even for a positive window. | `/*/*/DataRetentionServiceTests/C2896_Default_sweep_and_direct_prune_keep_a_200_day_old_task` | Enabled preview misses the eligible task. |
| PC-3 omitted, unconditional, duplicate | Drop the startup warning, emit it for zero or log twice. | `/*/*/DataRetentionPolicyTests/C2896_Startup_warns_once_only_for_a_positive_task_window` | Wrong warning count at 30 or 0. |
