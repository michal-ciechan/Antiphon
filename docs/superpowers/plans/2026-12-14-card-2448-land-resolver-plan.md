# CARD-2448: land spawns its conflict resolver on the owner runner

Task: Plan `92bad5eb`. Branch: `feat/card-task-92bad5eb`. Base: `8a86d5d5afe51273b8397e3c9a5116f484378722`.
Investigation: `docs/investigations/2026-12-14-land-conflict-resolver.md`.
The card is the acceptance source. No earlier CARD-2448 plan is on this branch.

A conflicted land spawns one Merge child. A branch that carries merge commits gets that child too, with the release-gates merge goal. A linear conflict keeps the rebase goal. The child is a Worktree task whose `RunnerId` is the owner's, so dispatch places it on the owner's runner. Kind and level stay the Merge/Medium chain. CARD-2445 (the startup kill) is a different card and is not in this plan.

Lane: checkpoints are `Any`. They do not pass `--runner` or `--platform`. `GET /api/runner-defaults` and `GET /api/session-runners` were read on 2026-12-14: a global default is set, kind defaults are empty, and more than one runner is registered and dispatch-eligible. The child copies the owner row's stored `RunnerId`. It does not read the global default.

This plan does not add a session that waits for input. The child is an ordinary delegated Merge task. With parking disabled there is no automatic release deadline (CARD-1083). A dead session is still failed by the existing sweep after `Delegation:DeadSessionFailGraceMinutes` (default 3). This plan does not change that grace and does not kill a live session.

## Decisions

### D-1. A merge-carrying conflict returns its files and takes the same spawn path

`AgentTaskLandingProtocol` today returns `merge_branch_needs_merge_role` with an empty conflict list (`AgentTaskLandingProtocol.cs` around 309-314). `AgentTaskLandService` spawns only when `result.Conflicts.Count > 0` (around 765-804), so the request completes Refused, the owner stays Succeeded, and the detail ends `No rebase resolver was spawned.`

Return the unmerged paths in that result. The existing conflict arm then blocks the owner, sets the request to `NeedsResolution`, records the Conflicted event, and calls `CreateMergeTaskAsync`. Do not also call `RefuseAsync`. The operation phase stays `Refused` with reason `merge_branch_needs_merge_role`. There is no new land state.

Replace the fixed tail of `MergeRoleDetail` with `A Merge-role child is spawned for these paths.` The file list, the fast-forward sentence, and the `--start-ref` sentence stay. The tail must remain inside the fixed text so the length-budget tests still see it after the cut.

A depth or task cap still returns a null child and records `merge task cap reached`. The request still stays `NeedsResolution`.

Rejected: a second spawn method. The land service already has one arm. Rejected: leaving the request Completed/Refused and spawning beside it. The live merge-carrying row then has no request for the helper outcome to attach to.

### D-2. Only the land-spawned child becomes a Worktree on the owner's runner

`CreateMergeTaskAsync` (`AgentTaskService.cs` around 4313-4430) sets `Workspace = Shared`, `WorkingDirectory` to the owner's stored path, and leaves `RunnerId` null. Null is displayed as `desktop`. `CreateAsync` refuses a runner-bound task that is not Worktree (`AgentTaskService.cs` around 1510-1511). This insert does not go through `CreateAsync`. Dispatch still reads the stored `RunnerId` and, for a Worktree row, cuts a worktree and prepares that runner.

When the caller passes a land goal (D-3):

- `Workspace = Worktree`
- `RunnerId` is the owner's stored value, including null when the owner is local
- `WorkingDirectory` is null
- `RepoPath` and `MergeTargetRef` stay the copies they are today
- `RequestedWorktreeBaseMode = Target` and `WorktreeBasePreviewJson` stays null, so dispatch skips the card-base walk (`AgentTaskDispatcher.cs` around 5996-5997)
- `WorktreeBaseRequestedRef` is the start SHA from D-3

`WorktreeBaseResolver` prefers that requested ref over `MergeTargetRef`. `CreateForTaskAsync` then starts the new branch there, including the Windows-slot arm, which uses the same selector. Do not add slot logic.

The reply-path call (`AgentTaskReplyService` merge-back, `landingTarget` null, no land goal) stays Shared, in the checkout that already holds the conflict, with `RunnerId` null. `WorktreeDefaultCallerTests.CommitAndMergeStayOnOwnedCheckout` must stay green.

Rejected: making every Merge child a Worktree. The merge-back helper has to edit the dirty checkout it was spawned into. Rejected: copying `RunnerId` onto a Shared row. The runner-bound shape is Worktree. Rejected: launching inside the owner's desktop path. That path is not on the owner's runner.

### D-3. The land service picks the goal. The child does not rebase a merge-carrying branch

Add `LandResolverGoal` next to `CreateMergeTaskAsync`: `RebaseOntoTarget` and `MergeReviewedTip`. The land service passes it. `CreateMergeTaskAsync` does not run `rev-list`.

| Goal | When | Start SHA (`WorktreeBaseRequestedRef`) | Push |
|---|---|---|---|
| `RebaseOntoTarget` | reason `rebase_conflict` | reviewed SHA: `ReviewedSourceSha` when it is a full id, otherwise `OriginalSourceSha` | `git push --force-with-lease=refs/heads/<owner branch>:<SourceRemoteSha> origin HEAD:refs/heads/<owner branch>` |
| `MergeReviewedTip` | reason `merge_branch_needs_merge_role` | `TargetBeforeSha` | `git push origin HEAD:refs/heads/<target>` with no force |

`RebaseOntoTarget` tells the child it is on a new branch started at the reviewed SHA, to rebase onto the target SHA, and not to push the target. It must not say the child is in the owner's worktree.

`MergeReviewedTip` is the release-gates Merge role (`docs/release-gates.md`, "Merging the rc line into master"). The child starts at the target tip, runs `git merge <reviewed SHA>`, and fast-forwards the target. It must not rebase. A fast-forward is the containing-target case; a merge commit is the behind-target case. One goal covers both.

Kind, level, and complexity stay `ResolveServerChildRoutingAsync(AgentTaskRole.Merge)` at `Delegation:DefaultComplexity` (Medium). Do not assign `AgentKind` or `ModelLevel` in this method. The legacy no-pin pair stays Claude Code at the Merge role-policy level (High).

Rejected: one goal string that both rebases and merges. The live failure mode is a rebase of a branch that already contains merge commits. Rejected: starting the merge child at the owner's tip. The push would not be a fast-forward of the target.

### D-4. Supersede only when the destination contains the reviewed SHA

`ResolveConflictedParentAsync` (`AgentTaskReplyService.cs` around 2606-2648) marks the Blocked Worktree parent Succeeded and, when the current request is pending `NeedsResolution` with a non-recovery mode, sets that request `Superseded`. It does not look at the target. The early return for a recovering request stays. A parent with no `CurrentLandRequestId` stays on today's path: Succeeded, land clocks cleared. `a_finished_merge_delegate_unblocks_its_conflicted_parent` covers that path and must stay green.

When the parent has a pending `NeedsResolution` request whose `RecoveryMode` is `None`:

1. Let `R` be `ExpectedSourceSha`. Let the destination be the owner's `MergeTargetRef` (the same ref the land used).
2. Try once for the repository mutation lease. Fetch that one destination ref. Then `merge-base --is-ancestor R <fetched tip>`.
3. If the lease is not acquired, the fetch fails, or `R` is not a full id, do not supersede. The owner stays Blocked. The request stays `NeedsResolution`. Write one Warning on the owner: `merge_helper_containment_unconfirmed`.
4. If `R` is an ancestor of the fetched tip, supersede as today. The Merged event says the destination contains `R`.
5. Otherwise do not supersede. The owner stays Blocked. The request stays `NeedsResolution`. Write one Warning and one Conflicted event: the helper succeeded and the destination does not contain `R`, so a rebased tip needs a new Review before land.

Use `ILandingGit` from the settlement scope, the same git the land uses. Do not add a second git wrapper. Do not wait on the lease. Do not mark the Refused operation `Landed`. The helper's push is the publication. Superseded is the request outcome.

The land sweep already returns without work when the request is `NeedsResolution` (`AgentTaskLandService` around 625). This plan does not add a retry arm.

Rejected: trusting a SHA parsed out of the helper's report. Rejected: superseding a linear rebase because the task branch moved. The target does not contain that rebase, which is the condition this decision adds.

### D-5. The reviewed-SHA signal is parentage, then the index path

`LandApproval` rejects evidence whose `ReviewedSourceSha` is not the expected SHA (`review_evidence_sha_mismatch`, `LandApproval.cs` around 112-113). The in-land index regen stays the publisher for a linear index-only conflict. `TryResolveIndexOnlyAsync` still returns immediately when the candidate has merge commits (`AgentTaskLandingProtocol.cs` around 1078-1079). `DerivedImpactIndexRegen.IsOnlyIndex` stays "exactly one path, and it is `tests/derived-impact-index.json`". A linear index-only conflict never spawns. A merge-carrying index-only conflict still spawns under D-1 and uses `MergeReviewedTip`.

After the helper pushes `P`, classify against reviewed SHA `R`:

| Class | Signal | Land request |
|---|---|---|
| Preserved | `P == R`, or `P` has at least two parents and `P^2 == R` | D-4 may supersede once the destination contains `P` (which then contains `R`) |
| Index-only | not Preserved, and `git diff --name-only R P` is exactly the derived-impact index | do not supersede. No new Review. The in-land regen remains the only publisher of this shape, and it does not spawn |
| Content edit | anything else | do not supersede. The Conflicted event names `P` and says the next land needs a Review whose `ReviewedSourceSha` is `P` |

A merge that resolves `getting-started.md` and keeps `P^2 == R` is Preserved. The reviewed commit object is unchanged. The conflict resolution sits in the merge commit. That is the release-gates publication.

A rebase or an amended reviewed commit is not Preserved. If the name-only diff from `R` to `P` is not exactly the index, it is a content edit and the old review does not cover `P`.

The server computes Preserved from the fetched objects when it decides D-4. Index-only and content edit are what the Conflicted text reports when Preserved is false. Do not invent a third land state for them.

Rejected: calling every resolved content path a content edit even when `P^2 == R`. That would refuse the merge publication this card tells the child to push. Rejected: extending the in-land rebase regen to a merge-carrying branch. That flattens the merges the refusal exists to keep.

### D-6. A dead Merge helper writes the same land warning the reply path already writes

`MergeHelperOutcome.RecordUnresolvedAsync` writes a Warning, a Conflicted event, and a `LandNotificationKind.Conflict` row, and it leaves the request `NeedsResolution`. Reply settlement calls it for a Failed or Canceled Merge helper. `CancelCoreAsync` calls it. `FailAndNotifyAsync` (`AgentTaskDispatcher.cs` around 4737-4778) does not. The dead-session sweep fails the task through `FailAndNotifyAsync`, which is why owner `70d5308b` has no "Merge helper ended" warning after helper `fa26eb63`.

Call `RecordUnresolvedAsync` from `FailAndNotifyAsync` after the task is Failed and before the save that follows `FailAsync`. The request stays `NeedsResolution`. Do not add a land state. Do not fail the owner. CARD-2445 stays out of this change: do not edit startup readiness, `KillAsync`, or the grace.

### D-7. The lease slice is recorded and not built

The two live lands held the git lock for about 15 seconds and stopped at the rebase, before verification.

`AgentTaskLandService` already releases the mutation lease before the verification build (around 739-745) and reacquires it afterwards. `RepositoryVerificationWindows.Inspect` still refuses another acquire while the marker names a live coordinator (`RepositoryVerificationWindows.cs` around 48-84). Deleting that marker before the build would let a second land reset the shared land worktree. The protocol comment at `AgentTaskLandingProtocol.cs` around 368 is that race. Do not do that.

`RemotePrepPushBudgetMinutes` defaults to 20. An ordinary worktree push uses that as a git timeout and does not hold the mutation lease; dispatch releases it after the worktree cut (`AgentTaskDispatcher.cs` around 6094) and a prepared runner launch takes no lease (around 5617-5626). A ref-only push does hold the lease for the push (`RemoteWorkspaceService.PushRefOnlyBranchAsync`, around 187-205). A waiting land records Held and the sweep retries every `LandSweepSeconds` (default 5) after yielding at most `LandYieldToDispatchMaxSeconds` (default 90).

Smallest later change, not this card: narrow the verification-window refusal so a second land can acquire when its preflight does not touch the live verification worktree, source path, or target ref. `Compatible` already sketches that exception for a preflight. It is not a blanket drop of the marker, and it is not a shorter push budget.

## Ground truth

| The card assumes | The code does |
|---|---|
| A merge-carrying conflict spawns a Merge child with the conflict files | The protocol returns `merge_branch_needs_merge_role` and an empty list. The land service spawns only when the list is non-empty. The detail says no resolver was spawned. The request completes Refused. The owner stays Succeeded. |
| The child runs on the owner's runner | `CreateMergeTaskAsync` leaves `RunnerId` null and sets Shared plus the owner's `WorkingDirectory`. Null is displayed as `desktop`. A runner-bound task must be Worktree. |
| A merge-carrying branch is integrated by merging the reviewed SHA from the target tip | The land-path goal rebases the owner branch and force-with-lease pushes that branch only. It does not push the target. The merge-back goal, used only when `landingTarget` is null, still rebases and then fast-forwards. |
| Helper success supersedes the land only when the target contains the result | Success always sets the Blocked Worktree parent Succeeded and supersedes a pending `NeedsResolution` request with `RecoveryMode.None`. The target is not read. |
| A dead helper is a visible landing outcome | The reply path and cancel path call `MergeHelperOutcome`. The dead-session sweep calls `FailAndNotifyAsync`, which does not. The request stays `NeedsResolution` with no owner warning. |
| Index-only regen stays in the land. A content edit needs a new Review | Linear index-only is regenerated in the land worktree and published as that operation's rebased head. A merge-carrying candidate skips that regen. `LandApproval` rejects a mismatched `ReviewedSourceSha`. Nothing classifies a helper's pushed tip. |
| Lands wait behind a long remote prep or a verification build | The mutation lease is already dropped before the verification build. The window marker still fences the next acquire. The 20-minute number is the remote-prep push timeout. Only the ref-only push holds the lease for that push. |

## Architecture

The change stays in the Application services that already own landing, the Merge child, reply settlement, and the dead-session failure. No new project, no new stored column, and no new interface. `LandResolverGoal` is a parameter on `CreateMergeTaskAsync`. Principles 2 and 5 in `docs/architecture-principles.md`: one spawn path, and the two goal texts live with that method.

Deletion test: if the parameter were removed, `AgentTaskLandService` and the merge-back caller would go back to one goal string. The parameter stays because a rebase of the owner branch and a merge from the target tip are different publications. The merge-back caller does not pass it.

## Existing tests affected

No migration, no public DTO or route, no remote script, and no statement budget.

These witnesses assert today's refusal or today's child shape. Code updates them in the red commit:

- `DelegationWorktreeTests` methods `C1637_merge_branch_containing_target_refuses_with_merge_role_path_and_spawns_no_resolver`, `C1637_merge_branch_behind_target_refuses_with_merge_role_path_and_spawns_no_resolver`, and `C1637_merge_branch_with_many_long_conflicts_refuses_with_a_bounded_detail_and_completes_the_request` (`DelegationWorktreeMergeBranchLandTests.cs`). They assert a Refused terminal, no Conflicted event, and no child.
- `LandMergeBranchWitnessTests.Merge_role_list_budget_leaves_room_for_the_fixed_text` and `Merge_role_list_keeps_its_count_when_the_fixed_text_is_over_budget`.
- `LandConflictFileSummaryTests.Merge_role_detail_stays_under_its_bound_with_long_refs_shas_and_names` asserts the old tail. The class's other bound checks stay.

`scripts/antiphon impacted-classes` will select rows whose globs name the edited files: `land-notification` and `dispatcher-ref-only-composition` (`AgentTaskDispatcher.cs`), `server-git-start-sites` (`AgentTaskReplyService.cs`), and `temp-family-registry` (`AgentTaskLandService.cs`). This card does not change notification delivery, ref-only composition, git process start, or the temp-family literal. Those rows are not the Code selection. Ordinary Code scope is the checkpoint table. A Merge runs `scripts/antiphon impacted-classes --range <base>..<tip>`.

These stay green and are in the table as regressions:

- `WorktreeDefaultCallerTests.CommitAndMergeStayOnOwnedCheckout` is not in the table. The new merge-back test in `LandConflictResolverSpawnTests` is the closed witness. The Slow class is not pulled in.
- `AgentTaskReplyIntegrationTests.a_finished_merge_delegate_unblocks_its_conflicted_parent`
- `LandGeneratedArtifactTests.Index_only_conflict_lands_regenerated_bytes`
- `LandMergeBranchWitnessTests.Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict`

## Slices

### S1. Red witnesses

Add `tests/Antiphon.Tests/Application/LandConflictResolverSpawnTests.cs` and rewrite the three C1637 assertions, the two witness tail assertions, and the summary-class tail assertion. Add `LandResolverGoal` and the `landGoal` / `startRef` parameters on `CreateMergeTaskAsync` without changing the child that is stored. Commit this red. The new tests fail on workspace, runner, start ref, and goal text. The C1637 tests fail on child count and request state.

`LandConflictResolverSpawnTests` methods, each one executed test:

1. `C2448_merge_child_copies_the_owner_runner_and_is_a_worktree`. Parent `RunnerId` is the fixture string `fixture-runner`, not a live runner id. `CreateMergeTaskAsync` is called with `landingTarget`, `RebaseOntoTarget`, and a full start SHA. The child has that `RunnerId`, `Workspace.Worktree`, null `WorkingDirectory`, `RequestedWorktreeBaseMode.Target`, and that start SHA.
2. `C2448_linear_land_child_rebases_from_the_reviewed_sha`. A full linear land whose owner `RunnerId` is `fixture-runner`. The child goal rebases onto the target, force-with-lease pushes the owner branch, and does not say the child is in the owner's worktree. The start ref is the reviewed SHA. The remote target is unchanged.
3. `C2448_merge_carrying_land_child_merges_from_the_target_tip`. A full land of a branch that contains a merge commit and conflicts. The child goal contains `git merge` and the reviewed SHA, pushes `HEAD:refs/heads/<target>`, and does not contain `--force-with-lease`. The start ref is `TargetBeforeSha`. The owner is Blocked. The request is `NeedsResolution`. The remote target is unchanged.
4. `C2448_merge_back_child_stays_shared`. `CreateMergeTaskAsync` without a land goal stays Shared, `RunnerId` null, and `WorkingDirectory` the owner's worktree.

The three C1637 methods keep their names. After the rewrite they expect one child, a Conflicted event, `NeedsResolution`, and no LandRefused terminal. The many-conflicts method still bounds the event detail and still does not push.

### S2. Spawn, placement, and goals

Implement D-1, D-2, and D-3. The S1 tests go green. Do not edit `GrokStartupReadiness` or `PtyAgentRunner.KillAsync`.

### S3. Containment gate

Add `C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha` and `C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha` on `AgentTaskReplyIntegrationTests`. Both use a scratch repository and a local bare remote, a Blocked Worktree owner, a pending `NeedsResolution` request with `RecoveryMode.None`, and a Succeeded Merge child settled through `OnTurnEndAsync`. The first does not move the target and stays Blocked with the request open. The second pushes a merge of the reviewed SHA onto the target and supersedes. Commit the two tests red, then implement D-4.

### S4. Dead-session warning

Add `C2448_dead_session_merge_helper_writes_the_owner_land_warning` on `DelegationDispatchRecoveryBoundaryTests`, beside the existing dead-session sweep. Seed a Blocked owner with a pending `NeedsResolution` request and a Dispatched Merge child whose session is already dead. Run the sweep. The helper is Failed, the owner gains one Warning whose detail names the helper, a Conflict notification exists for that request, and the request stays `NeedsResolution`. Commit that test red, then add the `FailAndNotifyAsync` call from D-6.

## Performance budget

No measured p95 exists for these methods on this dispatch. The budgets below are provisional. TestDesign replaces them with a measured p95 and a timeout of about twice that p95. A row that exceeds 30 minutes is a Debug task with the TRX, the source SHA, and the host load. Do not widen a timeout to absorb that.

Selection is the checkpoint table, project `tests/Antiphon.Tests` only. No AppHost and no web host. PostgreSQL is the shared `TestDbFixture` lifecycle, once per assembly. Each test that needs a database takes an isolated schema clone. Scratch git repos and bare remotes are per test. Build time and build-slot wait are reported on the CHECKPOINT line and are not part of the test-body budget. Per-test durations come from the row TRX. External time is git process time inside the scratch repos, plus the dead-session row's harness startup. Container start beyond the shared fixture is none.

New land and reply tests use `[Timeout(120_000)]`. That is about twice a provisional 45 to 60 second body (schema clone, scratch commits, one land or one settlement). The dead-session method uses the timeout the surrounding sweep tests already use. Do not raise it in this card. In-memory `MergeRoleDetail` tests need no extra timeout.

Phase budget, provisional, per scratch-git test: schema clone about 5 seconds, repo setup about 5 seconds, land or settlement body about 15 to 40 seconds, teardown inside the fixture dispose. Unknown until the TRX. The dead-session row's harness startup is the phase most likely to dominate that row. Record it rather than folding it into the body.

## Test roster

TestDesign adopts this table, measures the provisional minutes, and does not reopen D-1 through D-7. The red witness for S1, S3, and S4 is the same filter as its green row, run once before the fix and reported as an unlisted run with that reason. It is not a second row.

`### Checkpoints` is the closed Code list. One build of `tests/Antiphon.Tests`. Later rows reuse it on the same commit. CP-7 and CP-8 each name one method on that build, so the class and the method stay paired.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2448/` | spawn | `/*/Antiphon.Tests.Application/LandConflictResolverSpawnTests/*` | D-1, D-2, D-3 | 4 passed, 0 failed | 4 | 14 |
| CP-2 | S2 | CP-1 | c1637 | `/*/Antiphon.Tests.Application/DelegationWorktreeTests/(C1637_merge_branch_containing_target*)\|(C1637_merge_branch_behind_target*)\|(C1637_merge_branch_with_many_long_conflicts*)` | D-1 | 3 passed, 0 failed | 3 | 6 |
| CP-3 | S2 | CP-1 | detail-tail | `/*/Antiphon.Tests.Application/LandConflictFileSummaryTests/*` | D-1 | 9 passed, 0 failed | 9 | 2 |
| CP-4 | S2 | CP-1 | detail-tail-witness | `/*/Antiphon.Tests.Application/LandMergeBranchWitnessTests/(Merge_role_list_budget_leaves_room_for_the_fixed_text*)\|(Merge_role_list_keeps_its_count_when_the_fixed_text_is_over_budget*)` | D-1 | 2 passed, 0 failed | 2 | 2 |
| CP-5 | S3 | CP-1 | containment | `/*/Antiphon.Tests.Application/AgentTaskReplyIntegrationTests/(a_finished_merge_delegate_unblocks_its_conflicted_parent*)\|(C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha*)\|(C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha*)` | D-4, D-5 | 3 passed, 0 failed | 3 | 8 |
| CP-6 | S4 | CP-1 | dead-helper | `/*/Antiphon.Tests.Application/DelegationDispatchRecoveryBoundaryTests/C2448_dead_session_merge_helper_writes_the_owner_land_warning*` | D-6 | 1 passed, 0 failed | 1 | 8 |
| CP-7 | S2 | CP-1 | index-regen | `/*/Antiphon.Tests.Application/LandGeneratedArtifactTests/Index_only_conflict_lands_regenerated_bytes` | D-5 | 1 passed, 0 failed | 1 | 4 |
| CP-8 | S2 | CP-1 | linear-over-merges | `/*/Antiphon.Tests.Application/LandMergeBranchWitnessTests/Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict` | D-3 | 1 passed, 0 failed | 1 | 4 |
