# CARD-2440 Cold reset quarantines: automatic recheck of clean-refusal rows

Code task a259499e, 2026-12-15. Base `2bcfd9c06b`, re-checked against `origin/master` 84ac5e966a at start: no
CARD-2440 commit there, and the recheck selector in `RunnerWorkspaceSlotPool.RecheckSettledQuarantinesAsync` still
admits only `custody/lingering` and scan-incomplete `filesystem/reset` rows. No upstream plan; this Code task wrote
this one. Keep the change small.

## Card parts and what this slice does

| Part | State |
|---|---|
| (a) the clean refuses nested build or package paths (`Debug/net9.0/refs`, `ajv/lib/refs`) | Already fixed by CARD-2505 (8c4f24fed7, 6c6651aa14, on this base and on master). Witnessed by `C2420_DirectColdResetDeletesPackageAndSdkRefs` and `C2420_PendingColdResetReleaseDeletesPackageAndSdkRefs` (CP-2, unchanged tests). Activation needs the server2 runner roll that CARD-2505 needs. |
| (b) a cold reset releases its own quarantines | This slice (runner only). |
| (c) open-quarantine count and a degraded-pool warning in `/api/session-runners`, the pipeline view and an attention item | Not in this slice. The server has no slot-pool state today (no runner route returns the ledger, no DTO field); it needs a runner-to-server channel, a DTO and client work. Deferred to a follow-up plan. |
| server2-temp cold reset unhandled exception (TraceId 0HNQMGG09D9ME:00000003) | Not in this slice. No stack in the card; needs the server log. |

## Decisions

- **D-1. Cold-reset clean refusals are rechecked.** A `filesystem/cold-reset` row whose error is a clean refusal
  (`clean: ...`) naming no process (`pid=`) joins the automatic recheck. The row comes only from
  `CleanColdSlotAsync` after `PreflightFreeAsync` passed (owned, detached, HEAD on origin, only keep-list residue, no
  marker, no holder, no unpushed reflog commit), so what is left is ignored output the clean could not prove.
- **D-2. Settled release clean refusals are rechecked.** A settled `filesystem/reset` row whose error is such a clean
  refusal records `SettledLeaseGeneration`, as the scan-incomplete rows do (CARD-2403). The 2026-12-13 ordinary
  releases (`ws-07-d2`, `ws-11-d2`) were this shape. Rows recorded before this change keep a null generation and
  are not rechecked (no authority is inferred for them).
- **D-3. The recheck re-proves custody and grants nothing by row kind.** A cold-reset row has no task and no lease:
  ownership is proved by slot id and directory generation (and the direct store's directory identity), without the
  lease stamp. The unpushed check uses the reflog, HEAD and the recorded quarantine head, without a branch: a Free
  slot's old `slot.Branch` may now be another slot's live branch. Holders, a fresh origin fetch, dirt with tracked
  index flags, markers, nested custody (CARD-2505) and the no-follow disposal all run as for settled rows. Evidence
  retention runs only when the row names a task.
- **D-4. No new gate on the degraded bound.** `MaxQuarantinedDirectories` and `workspace_slot_pool_degraded` are
  unchanged. Maintenance already runs before each slot lease (`PhoneHomeCommandDispatcher`, at most every
  15 minutes), so a queued task's retry triggers the recheck that clears the bound.

## Verification

### Witnesses (new, `C0824WorkspaceSlotRehomeTests`, Native Linux)

| ID | Test | Shape | Expect |
|---|---|---|---|
| V-1 | `C2440_ColdResetCleanRefusalQuarantineAutoReleases` | Free slot with a FIFO under `bin/Debug/` (the clean's `unproven_content` stands in for `protected_repository`), cold reset, `MaxQuarantinedDirectories = 0` | `filesystem/cold-reset` row, lease refused `workspace_slot_pool_degraded`; first recheck `automatic: unproven_content`; after the FIFO is removed the row closes `Pushed`, the worktree and its registration are gone, the auto-release attention is recorded and the next lease succeeds |
| V-2 | `C2440_ColdResetQuarantineHoldsLaterWork` | As V-1, then an untracked file, then a local commit in the quarantined tree | `automatic: dirty_or_status_unknown`, then `automatic: unpushed_or_history_unknown`; the file survives, the row stays open |
| V-3 | `C2440_SettledReleaseCleanRefusalAutoReleases` | Settled release with a FIFO under `bin-c2440/` (warm clean, not keep-list) | `filesystem/reset` row with `SettledLeaseGeneration`; `automatic: unproven_content`; after removal the row closes and the worktree is gone |

All three are red before the fix (the row is never selected, so `Outcome` stays null or the generation is null).

### Regression guards (existing, unchanged, same class)

R-1 `C2126_Settled_quarantine_requires_execution_and_preserves_nested_repository`, R-2
`C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean` (unsettled release stays open), R-3
`C2061_QuarantineRecoveryClosesOneDurableRecord`, R-4 `C2061_UnreadableTaskBranchHoldsQuarantine`, R-5
`C2505_SettledQuarantineWithBuildGitNamesAutoReleases`, R-6 `C0824_QuarantinedDirectoryBoundHoldsPool` (unsettled
`filesystem/reset` status failures, not clean refusals, still hold the pool).

### Positive controls (pending for SourceLanding Mutation)

| PC | Mutation | Must turn red |
|---|---|---|
| PC-1 | Drop the cold-reset predicate from the recheck selector | V-1, V-2 |
| PC-2 | Drop the clean-refusal clause from the settled reset predicate | V-3 |
| PC-3 | Pass `entry.Branch` instead of null for unsettled rows in the unpushed checks | none expected red (a stale branch is pushed in the fixture); Mutation decides whether a witness is missing |
| PC-4 | Skip `DirtAsync` in the recheck | V-2 |
| PC-5 | Skip `UnpushedAsync` in the recheck and the disposal | V-2 |
| PC-6 | Accept `pid=` in the clean-refusal predicate | none in this slice (no holder-named clean fixture); Mutation decides |

### Red run (stated, unlisted)

After the red commit, on Native Linux, native output:
`scripts/antiphon build-slot --label c2440-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests -- --treenode-filter '/*/*/C0824WorkspaceSlotRehomeTests/C2440_*'`
Expect 3 executed, 3 failed.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.SessionRunner.Tests -> bin-c2440/ | slot-recheck | `/*/*/(C0824WorkspaceSlotRehomeTests*)\|(C1722GitTimeoutBudgetTests*)/*` | V-1 to V-3, R-1 to R-6, C1722 budget table | all listed, 0 failed | 186 | 12 | true |
| CP-2 | S1 | tests/Antiphon.SessionRunner.Tests -> bin-c2440/ | slot-recheck | `/*/*/C0824WorkspaceSlotResetTests/C2420_*` | card part (a), CARD-2505 witnesses | all listed, 0 failed | 2 | 3 | true |

- **Min arithmetic:** Rehome 33 existing cases plus 3 new is 36. C1722 is 147 plus 3 new budget rows is 150.
  Total 186. If the run differs, the report states the corrected arithmetic; `Min` is never lowered to fit a run.
- **Suffix check:** no other class in the assembly starts with `C0824WorkspaceSlotRehomeTests` or
  `C1722GitTimeoutBudgetTests`.

## Performance budget

Each new method is one lease, one release or cold reset and two or three recheck passes, about 2 s on loaded
server2, under the class `[Timeout(60_000)]` Git floor. Provisional 1.600 s budget rows as CARD-2505. Production
cost: at most `QuarantineChecksPerPass` (4) rechecks per maintenance pass, as before; each is one origin fetch and
one inventory.

## Existing tests affected (CARD-1782)

`RunnerWorkspaceSlotPool.cs` maps to the slot classes named in the CARD-2505 plan. Under the land-quicker rule Code
runs the changed classes (Rehome, C1722) plus the part (a) witnesses. The rc runs the rest. No migration, DTO,
route or contract change.
