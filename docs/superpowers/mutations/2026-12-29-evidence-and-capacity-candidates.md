# CARD-1214 and CARD-1600 unbound controls

Original Code and landing owner `b4d2c27a-e9ca-46bb-8a58-e4f851b770dc`.
[Verification plan](../plans/2026-12-29-evidence-and-capacity-lock-order.md).
All variants await caller-commissioned SourceLanding Mutation. Bind at the landed source.
Use the exact method in each row for baseline, defect and restoration. Require fresh TRX,
the specified failure, and green after restoration. No build or environment failure counts.

## CARD-1214

Project `tests/Antiphon.Tests.Release`. The two cold cases exercise the fixture itself.
A failure in the local transfer, index creation or initial absence check gives no credit.

| Variant | Method filter | Compiling defect and expected observation |
|---|---|---|
| PC-1 | `/*/*/EvidenceGitFixtureTests/Anchored_fixture_reads_the_complete_tree_from_a_cold_partial_clone` | Limit the preparation inventory to the anchor's `.antiphon` subtree by appending `"--", ".antiphon"` to rev-list. Both cases must reach the borrowed-tree comparison. The historic outside.txt blob is unavailable there, with size BAD. |
| PC-2a | `/*/*/EvidenceDiffGuardTests/Refuses_unverifiable_ranges_and_objects` | Omit the object ID from the cat-file refusal. The missing-object diagnostic assertion fails. |
| PC-2b | `/*/*/EvidenceDiffGuardTests/Refuses_unverifiable_ranges_and_objects` | Return zero for malformed BlobSize output. The invalid-size exit assertion fails. |
| PC-2c | `/*/*/EvidenceSupplementalDeletionGuardTests/Refuses_nonrecoverable_deleted_blob` | Omit the object ID on tree_size refusal. The inventory diagnostic assertion fails. |

## CARD-1600

Project `tests/Antiphon.Server.CapacityAdmission.Tests`. Each variant selects only
`/*/*/CapacityLockOrderTests/C1600_settlement_and_row_holder_complete_without_deadlock`
with its five arguments. The two transactions may choose either deadlock victim. Require a
PostgreSQL 40P01 for cycle cases. A lock timeout or a setup exception gives no credit.

| Variant | Compiling defect and expected observation |
|---|---|
| PC-3 (W-1) | Move LockSupersedeRowsAsync after TakeProviderLockAsync. The quota and wall-reroute task holders complete a cycle. |
| PC-4a (W-3) | In the fenced SaveChangesAsync path alone, replace the helper call with locks on session then task. The quota-fenced-no-wait session NOWAIT assertion fails. |
| PC-4b | In CapacityRecoveryStore.LockSupersedeRowsAsync acquire only the task row. The quota-fenced-session case encounters a cycle. |

The earlier CARD-1593 S1 cancel and retry wrap controls need the supersede pre-lock removed
in addition to the historical transaction wrap. Those controls belong to their original pack.

### CARD-1600 repair after Review 24d0db54

Use `tests/Antiphon.Tests`, class `SettlementLockOrderTests`, one method per variant.
The four overlaps require both victim arguments. The first three use the reply store's
deferred save. The wall witness completes the provider edge from the same row holder.
Use the [repair plan](../plans/2026-12-29-card-1600-settlement-repair.md) and retain a
baseline, expected red, restore record and green for each variant.

| Variant | Method filter | Defect and required red |
|---|---|---|
| PC-5 | `/*/*/SettlementLockOrderTests/Check_start_rechecks_in_flight_tasks` | Move the reserved task lock loop after the session locks. Check or settlement deadlocks with 40P01. |
| PC-6 | `/*/*/SettlementLockOrderTests/Reset_fails_only_still_open_work` | Swap the two ordered row reads in LockResetRowsAsync. Reset or settlement encounters 40P01. |
| PC-7 | `/*/*/SettlementLockOrderTests/Pickup_finish_respects_the_winning_settlement` | Swap the two explicit locks in FinishAsync. Pickup or settlement encounters 40P01. |
| PC-8 | `/*/*/SettlementLockOrderTests/Wall_adoption_waits_before_taking_provider` | Remove the new-adoption row reservation. The session FK and provider create 40P01. |
| PC-9 | `/*/*/SettlementLockOrderTests/Supersede_locks_both_task_ids_in_order` | Omit the task ID swap. NOWAIT on the larger task fails. |
| PC-10 | `/*/*/SettlementLockOrderTests/Acknowledged_reset_retries_only_the_database_work` | Omit RetrySave after rollback. The second apply rejects the operation as unknown after the verified save failure. |
| PC-11 | `/*/*/SettlementLockOrderTests/Reset_preserves_the_child_completion_note` | Restore FOR UPDATE only on reset's session rows. Require 40P01 on reset and on enqueue in their respective detector orders. |
| PC-12a | `/*/*/SettlementLockOrderTests/Supersede_locks_both_task_ids_in_order` | Restore LockAsync on the second reserved task. KEY SHARE NOWAIT fails with 55P03 on AgentTasks. |
| PC-12b | `/*/*/SettlementLockOrderTests/Supersede_locks_both_task_ids_in_order` | Restore LockAsync on the fenced session. KEY SHARE NOWAIT fails with 55P03 on AgentSessions. |
| PC-13 | `/*/*/SettlementLockOrderTests/Failed_reset_read_leaves_the_preview_usable` | Consume before reading the drain. After the missing-table error, the second apply rejects the ticket as unknown. |
| PC-14 | `/*/*/SettlementLockOrderTests/Acknowledged_reset_retries_only_the_database_work` | Replace the expiry in the error detail with a fresh 15-minute deadline after the failed save. The original expiry assertion fails. |
