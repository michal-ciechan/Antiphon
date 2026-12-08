# CARD-2368 round 3 Code verification (task 779d8299)

Continuation of Codex task 038a9281. No source changes were needed: the pushed commits
`9e61be346bdefb61776940e7f7e32c062d53bb36` (witnesses, swap hook moved after the existing pathname and mount checks)
and `1b4cdf1f8bd5bc5698070d5397bc10873ec5108b` (repairs) close the three round-2 blockers from Review 5e4f7f5e.
Landing owner: Code task 5d560c38-5fa9-49a4-887e-1948357dc7d5.

| Blocker | Witness | Witness commit | Repair tip |
| --- | --- | --- | --- |
| 1. Two-hex fanout symlink (custody) | CP-3 | 1 executed, 1 failed: external tag no longer resolves in the symlink layout | passes inside CP-6 |
| 2. Own cleanup handles counted as holders | CP-5 | 1 executed, 1 failed: `lingering: pid=26478 argv0=dotnet kind=fd` with the production observer | passes inside CP-6 |
| 3. Replacement swap at the same point | CP-4 | 1 executed, 1 failed: `File.Exists(assembly)` | passes inside CP-6 |

CP-3 runs its layouts in sequence; the witness run stopped at the symlink layout, so the separately selected
link layout has green evidence only. The fanout-symlink refusal applies anywhere under a protected repository tree
(fail-closed quarantine). Residual: the final `unlinkat` is name-based after the last check.

Unedited CHECKPOINT lines (red rows ran in a temporary detached worktree at the witness commit):

```
CHECKPOINT CP-3 commit=9e61be346bdefb61776940e7f7e32c062d53bb36 build=ok filter=/*/*/C0824WorkspaceSlotResetTests/C2368_ReleasePreservesLooseOnlyAlternateUnderCheckpointProject executed=1 passed=0 failed=1 skipped=0 trx=/tmp/claude-1654/-work-worktrees-ws-02-d4/36b4cac9-2614-4ef5-b2a8-2bbaf17b6a52/scratchpad/red/.antiphon/c2368-r3/CP-3-20261208-114646-6cf4/run.trx slot=granted waited=0s dirty=0 source=9e61be346bdefb61776940e7f7e32c062d53bb36 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-4 commit=9e61be346bdefb61776940e7f7e32c062d53bb36 build=ok filter=/*/*/C0824WorkspaceSlotResetTests/C2368_ReleaseQuarantinesAndRetainsReplacedReferenceAssembly executed=1 passed=0 failed=1 skipped=0 trx=/tmp/claude-1654/-work-worktrees-ws-02-d4/36b4cac9-2614-4ef5-b2a8-2bbaf17b6a52/scratchpad/red/.antiphon/c2368-r3/CP-4-20261208-114914-c0c7/run.trx slot=granted waited=0s dirty=0 source=9e61be346bdefb61776940e7f7e32c062d53bb36 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=9e61be346bdefb61776940e7f7e32c062d53bb36 build=ok filter=/*/*/C0824WorkspaceSlotResetTests/C2368_ColdReleaseClearsOutputUnderTrackedGitNamedProject executed=1 passed=0 failed=1 skipped=0 trx=/tmp/claude-1654/-work-worktrees-ws-02-d4/36b4cac9-2614-4ef5-b2a8-2bbaf17b6a52/scratchpad/red/.antiphon/c2368-r3/CP-5-20261208-115051-3ff7/run.trx slot=granted waited=0s dirty=0 source=9e61be346bdefb61776940e7f7e32c062d53bb36 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=1b4cdf1f8bd5bc5698070d5397bc10873ec5108b build=ok filter=/*/*/C0824WorkspaceSlotResetTests/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-02-d4/.antiphon/c2368-r3/CP-6-20261208-115305-c61e/run.trx slot=granted waited=0s dirty=0 source=1b4cdf1f8bd5bc5698070d5397bc10873ec5108b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-7 commit=1b4cdf1f8bd5bc5698070d5397bc10873ec5108b build=ok filter=/*/*/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-02-d4/.antiphon/c2368-r3/CP-7-20261208-115417-cfa7/run.trx slot=granted waited=0s dirty=0 source=1b4cdf1f8bd5bc5698070d5397bc10873ec5108b sourceState=clean buildSource=verified sourceMode=head
```

evidence-diff `--base a23de796179f259fbe76a4877a8faa285c7fd384`: 2 commits, 0 violations. Merge-tree against
master `b56fd0dd5295fddfda855b70a95dda60dd9d0a42`: clean. All PCs remain pending for Mutation.
