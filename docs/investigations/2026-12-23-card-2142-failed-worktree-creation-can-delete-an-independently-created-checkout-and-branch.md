# CARD-2142 — Failed worktree creation can delete an independently created checkout and branch

**Recommend closing as an unsupported outside write under CARD-2590.** The deletion still reproduces. It required a separate Git process to take the exact task path and branch after admission. A second Antiphon manager was refused. No production loss was established.

## Master and ownership

Antiphon card `d01bf5ee-e658-4d1e-952a-de928bff32ea` has one revision (dispatch) and no verdict. The original witness survives at `2c11785bcce2967c59413c163119e2394930867a`, `docs/superpowers/plans/2026-11-29-card-2137-inherited-custody-hazards.md:3–10`. The rollback method is identical at pre-slice `1fc6a0b4708a64d0056185eca01e4fe50292141c`, measured HEAD `29d5afd4cded88d830438c16666adbc2b19ea742` and fetched master `f7711d3bf63da4c272a30c1b9fe1ff36882fe114`. [CARD-2137](../../tests/Antiphon.Server.Git.Tests/Infrastructure/WorktreeManagerTests.cs#L212) covers a branch already present before creation. [CARD-2546](../session-runtime-invariants.md#L490) covers runner slots.

The [server manager](../../server/Infrastructure/Git/WorktreeManager.cs#L58) holds the [repository lease](../../server/Infrastructure/Git/RepositoryMutationLease.cs#L45) and exclusive path lock through rollback. It checks that the directory and branch are absent, then saves a pending creation ID and starting SHA before launching Git (`WorktreeManager.cs:81–140,775–779`). [CARD-0448](../superpowers/plans/2026-09-08-card-0448-code-continuation4-report.md#L140) names the lease and unfinished intent as rollback authority. I therefore treat the task as owning the reserved path at this point. [CARD-2590](../project-context.md#L19), landed in `cd0bb7eeab5aec489f5b98fee757da6dd6f209a9`, classifies [outside writes after admission](../orchestration-loop.md#L727) as unsupported.

## Reproduction and verification

A temporary slot-gated probe called `CreateAsync(repo, "task-deadbeef", "HEAD", ct)` in fresh two-commit repositories on Linux, Git 2.47.3 and .NET 9.0.23. Its synchronous logger ran the competing operation at [the add debug message](../../server/Infrastructure/Git/WorktreeManager.cs#L1362), before process start. All seven outcomes repeated with `ANTIPHON_GIT_INPROCESS=off`. Selected Git Trace2 starts and exit codes from that run on 2026-12-23 UTC use `<path>` for the scratch checkout.

```text
17:51:23.744835  show-ref --verify --quiet refs/heads/feat/card-task-deadbeef  exit=1
17:51:23.865003  worktree add -b feat/card-task-deadbeef <path> HEAD          exit=0
17:51:24.076064  worktree add -b feat/card-task-deadbeef <path> HEAD          exit=255
17:51:24.239734  worktree remove <path>                                       exit=0
17:51:24.268657  update-ref --no-deref -d refs/heads/feat/card-task-deadbeef 2656a109478728fc3c1a513b85a093194c8e35e0  exit=0
17:51:24.277002  show-ref --verify --quiet refs/heads/feat/card-task-deadbeef  exit=1
```

The first add was independent. Git rejected the manager's add because the branch existed. [Rollback](../../server/Infrastructure/Git/WorktreeManager.cs#L1244) matched its own pending intent, one unlocked registration, common Git directory, branch, starting SHA and empty status including ignored files. None identifies which process created the registration. Lines 1272–1279 removed it, found no remaining checkout of the branch, deleted the unchanged ref and cleared the intent.

| Condition | Observed result in both runs |
| --- | --- |
| Branch already present | Conflict, branch preserved |
| Checkout already present | Conflict, checkout and branch preserved |
| Second manager at add | 409 `repository_busy_or_child_recovery_required`, first succeeded |
| Independent clean checkout at HEAD | Exit 255, directory, registration, ref and intent gone |
| Same with an untracked file | Exit 255, checkout, ref and pending intent retained |
| Independent clean checkout at HEAD^ | Exit 255, checkout, ref and pending intent retained |
| Manager's own clean add, post-checkout hook exits 1 | Exit 1, rollback cleared checkout, ref and intent |

The [existing hook tests](../../tests/Antiphon.Tests/Application/DelegationWorktreeTests.cs#L181) require preserving unknown files and cleaning up an empty failed add. No supported competing creator was found. Production frequency and Windows behavior remain unmeasured. This report requires no restart or runner rollout. A future change to [the server's WorktreeManager](../../server/Composition/AntiphonComposition.cs#L1319) would require [server activation on the containing rc](../orchestration-loop.md#L433) only.

## Not done, noted

If a supported competing creator emerges, revisit proof of creation by this invocation at rollback. Repeating the absence check cannot establish it.
