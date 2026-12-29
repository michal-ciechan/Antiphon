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
