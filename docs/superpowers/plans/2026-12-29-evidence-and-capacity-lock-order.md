# Cold evidence fixtures and capacity lock order

[Investigation](../../investigations/2026-12-28-old-cards-d.md) at task base `4f6a87ebbdac3653da7c550c8e4a2baefd929f2f`. Use the assigned checkout and head-mode checkpoints. Each red group runs on its test commit. Run Final with analyzers on, sharing each project build.

## Verification design

- V-1 (CARD-1214). Compare both entries of a two-blob tree at one commit in an owned complete repository and through a shared clone of its cold partial clone. Prove both objects absent before borrowing. Size the whole tree, including outside evidence. Keep the original anchor, inventory oracle and all eight historical anchored tests.
- V-2. For an absent object and a successful Git response with an invalid size, require evidence-diff to return 2, identify the object and omit a success summary. Preserve the policy and all four evidence classes.
- V-3 (CARD-1600). Adapt W-1 and W-2 from the October draft at `92ea682d` to the current split assemblies. Exercise quota with and without the runtime fence, and a real 503 capacity wall through turn end. Hold a task row while the dirty save tries to commit, observe the waiter and complete the competing provider acquisition. Require both paths to finish without abort, no advisory key in the waiter and the exact persisted task and superseded wait. The older session-limit example now blocks for quota.
- V-4. Hold the fenced session instead of the task to expose the session/provider edge. With no wait row, probe session NOWAIT while the fenced save waits for the task (W-3). Use the shared test Postgres with one isolated schema per argument, the existing bounded lock probe and no new sleeps. Preserve the transaction and identity predicates.
- R-1. Inspect fresh TRX membership and build provenance, check the OS branches and impacted globs, run evidence-diff from the full base and require a clean merge-tree against fetched master.

## Performance budget

The release assembly uses the Git-only limiter and the existing bounded Git helper. Use a local filtered transfer, no historical checkout. Shared setup is the existing Git object store. Only the cold witness needs a private origin. The old 41-case Linux selection took about 190 seconds, with eight failures. Provisional estimates below include cold builds. Retain timing, build and TRX evidence under `.antiphon/checkpoints/` and compare with the next rc under CARD-1404. No timeout changes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | git-red | tests/Antiphon.Tests.Release | cold | `/*/*/(EvidenceGitFixtureTests*)\|(EvidenceDiffGuardTests*)/(Anchored_fixture_reads_the_complete_tree_from_a_cold_partial_clone*)\|(Refuses_unverifiable_ranges_and_objects*)` | V-1, V-2 | Cold fixtures and missing diagnostic fail | 3 | 5 | |
| CP-2 | lock-red | tests/Antiphon.Server.CapacityAdmission.Tests | overlap | `/*/*/CapacityLockOrderTests/C1600_settlement_and_row_holder_complete_without_deadlock` | V-3, V-4 | Four cycles and one session assertion fail | 5 | 8 | |
| CP-3 | final | tests/Antiphon.Tests.Release | evidence | `/*/*/(EvidenceGitFixtureTests*)\|(EvidenceApprovedFixtureGuardTests*)\|(EvidenceDeletionGuardTests*)\|(EvidenceDiffGuardTests*)\|(EvidenceSupplementalDeletionGuardTests*)/*` | V-1, V-2 | All pass | 46 | 6 | |

## Mutation handoff

Pending method-scoped SourceLanding controls. PC-1 remove the anchor fetch and expect the cold comparison to fail. PC-2a omit the object ID on cat-file failure and PC-2b return zero on malformed size. Both must fail `EvidenceDiffGuardTests/Refuses_unverifiable_ranges_and_objects`.
