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

### R1. Review r1 D-1 repair: a land child never merges back

Review 5f71aa29 found that the land child, a Worktree task whose `MergeTargetRef` is the target, reached ordinary Worktree settlement on success: `MergeBackAsync` rebased its branch onto the local target and advanced it (rebase goal: local target at the unreviewed P, later lands refuse `target_local_ahead`), or flattened merge commit M, conflicted, blocked the child and spawned a legacy grandchild (merge goal). `AgentTaskService.IsLandResolverChild` names the row shape `CreateMergeTaskAsync` writes for a land child (Merge role, Worktree, a parent, `RequestedWorktreeBaseMode.Target`). `MergeBackAsync`, which both the ordinary and the bind-refusal recovery settlement callers use, gives such a child no-change cleanup only: the branch is kept, the local target ref and its checkout are untouched, and the containment gate alone decides the owner's request. `MergeReviewedTip` and `RebaseOntoTarget` each get one red-first test that settles a land child through the real `OnTurnEndAsync` (CP-9, CP-10). CP-1 binds the predicate to the real spawner. Advisory: the uncontained Warning/Conflicted text says a plain `land --expected-source-sha P` fails with `land_request_identity_conflict` while the request expects R, and only a recovery land (`--from-task`, Code owners only) gets through. `MergeRoleDetail`'s list budget is PC-4's target.

## Performance budget

Measured on 2026-12-14 at `7c385d37b6f6e3837b9afb3fc6831826e8e80620`, 24-core Linux, slot wait 0s on every row. The one-minute load was 14.42 when the build row started (the gate waited from 16.59). Later rows started while load was 15.9 to 28.4, so those walls are conservative. Every sample is n=1, and that sample is the p95. TRX stays gitignored under the measurement results root.

| Proxy | Wall | Body | Executed |
|---|---:|---:|---:|
| M-3 `LandConflictFileSummaryTests/*` (builds `bin-c2448/`) | 807s | 5.3s host, each test under 22ms | 9 passed |
| M-4 the two `Merge_role_list_*` methods, `--no-build` | 74s | under 19ms | 2 passed |
| M-2 the three `C1637_merge_branch_*` methods, `--no-build` | 95s | 6.88s, 1.27s, 1.21s | 3 passed |
| M-8 `Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict` | 85s | 7.05s | 1 passed |
| M-7 `Index_only_conflict_lands_regenerated_bytes` (no trailing star) | 137s | 12.91s | 1 passed |
| M-5 `a_finished_merge_delegate_unblocks_its_conflicted_parent` | 119s | 10.64s | 1 passed |
| M-6 `C1182_Gone_parent_stamps_the_lost_note_once` | 104s | 14.20s | 1 passed |

M-3's 807s includes about 46s to build the checkpoint tool and 5.3s of tests, so the test-project build plus host is about 756s. CP-1 pays the tool build as well. CP-5 and CP-6 run later in the same `checkpoints run` and pay the 756s fresh-output compile. `[Timeout]` values below are about 2x the test body. `EstimatedMinutes` is about 2x the row wall, and for a row that builds it includes that build. The importer's `max(15, 3 * EstimatedMinutes)` kill deadline is not this budget (CARD-1720). CP-1, CP-5, and CP-6 will warn that the derived kill deadline exceeds 45 minutes. The deadline is not capped. Do not add `totalTimeoutMinutes`. A row whose wall exceeds 30 minutes is a Debug task with the TRX, this SHA, and the host load. Do not widen a timeout to absorb that.

Selection is the checkpoint table, project `tests/Antiphon.Tests` only. No AppHost and no web host. PostgreSQL is the shared `TestDbFixture` lifecycle, once per assembly. Each test that needs a database takes an isolated schema clone. Scratch git repos and bare remotes are per test. Container start beyond the shared fixture is none.

Timeouts for methods this card adds, from the neighbor bodies above:

- `C2448_merge_child_copies_the_owner_runner_and_is_a_worktree` and `C2448_merge_back_child_stays_shared`: `[Timeout(30_000)]`. Neighbor sweep body 14.2s.
- `C2448_linear_land_child_rebases_from_the_reviewed_sha`: `[Timeout(30_000)]`. Neighbor land bodies 6.9s and 12.9s.
- `C2448_merge_carrying_land_child_merges_from_the_target_tip`: `[Timeout(60_000)]`. One land plus the cap arrangement, proxy about 30s.
- `C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha`: `[Timeout(60_000)]`. Two settlements, neighbor 10.6s each.
- `C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha`: `[Timeout(120_000)]`. About six settlements at the 10.6s neighbor, proxy about 60s.
- `C2448_dead_session_merge_helper_writes_the_owner_land_warning`: `[Timeout(30_000)]`. Neighbor 14.2s. The class `[Timeout(90_000)]` stays. Do not raise it. 30s is inside that cap, so this is not a budget gap.

Existing C1637, summary, witness, index-only, and linear-over-merges methods keep their current timeouts. Their bodies are under 15s. In-memory `MergeRoleDetail` tests need no extra timeout. The no-build row wall of 74s to 137s is process startup around those bodies, and `EstimatedMinutes` carries that startup.

## Test roster

The closed Code list is the single `### Checkpoints` table at the end of Verification design. TestDesign adopts CP-1 through CP-8 and does not reopen D-1 through D-7. The red witness for S1, S3, and S4 is the same filter as its green row, run once before the fix and reported as an unlisted run with that reason. It is not a second row.

CP-7 and CP-8 each name one method, so the class and the method stay paired. The measurement selected exactly those methods (1 passed each), the three `C1637_merge_branch_*` methods (3 passed), the two witness methods (2 passed), and the nine summary results (9 passed). The linear C1637 method was not selected.

## Verification design

### Inspection

Bodies read at `7c385d37b6f6e3837b9afb3fc6831826e8e80620`: `AgentTaskLandingProtocol.MergeRoleDetail` and the empty-list merge-branch return; `AgentTaskLandService` conflict arm (the stage reference `merge task cap reached` when the helper is null); `CreateMergeTaskAsync`; `ResolveConflictedParentAsync`; `FailAndNotifyAsync` and `FailAsync` (the inner `SaveAsync`); `MergeHelperOutcome.RecordUnresolvedAsync`; `LandNotificationPayload.Create`; the C1637 methods, the summary and witness tail tests, `a_finished_merge_delegate_unblocks_its_conflicted_parent`, `Index_only_conflict_lands_regenerated_bytes`, `Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict`, and the dead-session class timeout. `C753_MergeHelperCannotMakeConflictedRecoveryOwnerLandable` is the existing recovering-request witness and stays outside the table.

In-flight overlap, re-read this session:

- CARD-2445 `feat/card-task-950850b3` tip `ccd8c2cb20474eec9dd67f737308591384f96798` edits the launch-readiness plan, `RunnerLaunchDeferredException.cs`, `RunnerReadRefusedException.cs`, `AgentSessionLaunchQueue.cs`, `AgentSessionService.cs`, `RunnerTerminalSession.cs`, `SessionRunnerHttpClient.cs`, `RunnerLaunchReadRefusalTests.cs`, and `AgentStartRecoveryTests.cs`. None of those are this plan's land files.
- CARD-2154 tip `b8ceaa8dc6cdc2b47e996fc7500ff35572060c16` is an ancestor of `origin/master` `6517fd443eff371fcb3d3c286800dd6715cfe617`, so it is not an unmerged edit. Its merge diff includes `docs/features/012-review-engine/getting-started.md` and `tests/derived-impact-index.json`. This plan names both and edits neither.
- CARD-2438 `origin/feat/card-task-27f5f4c5` tip `185768e6364929dd00ef967d4974725e5a75a920` edits `AgentSessionService.cs`, `RunnerRetireService.cs`, `AgentSessionServiceIntegrationTests.cs`, and `RunnerRetireServiceUnitTests.cs`. None are this plan's land files. CARD-2445 and CARD-2438 both edit `AgentSessionService.cs`. This card does not.

`fixture-runner` is the stored `RunnerId` string on the owner row. It is not a registered runner. `CreateMergeTaskAsync` does not call `CreateAsync`, so unknown-runner validation does not run. Do not assign `AgentKind` or `ModelLevel` in that method.

The provisional CP-5 and CP-6 `Build` cells said `CP-1`. The importer rejects a reused build when `After` differs (`PlanTableImporter`: "a reused build requires the same After group"). That correction keeps the adopted filters, Min, Expect, groups, and ids. CP-5 builds `tests/Antiphon.Tests -> bin-c2448-s3/`. CP-6 builds `tests/Antiphon.Tests -> bin-c2448-s4/`. CP-2, CP-3, CP-4, CP-7, and CP-8 stay on CP-1 because their `After` is S2.

### Delivery inventory

- D-1/D-2/D-3 child. Producer: the conflict arm calls `CreateMergeTaskAsync`. Destination: one Queued `AgentTask` row. The tests do not launch a runner. Durable receipt: the child row's `RunnerId`, `Workspace`, `WorkingDirectory`, `RequestedWorktreeBaseMode`, `WorktreeBaseRequestedRef`, and goal text. Depth or task cap: the child is null, the request stays `NeedsResolution`, and the Rebase stage reference is `merge task cap reached`. That arrangement sits inside `C2448_merge_carrying_land_child_merges_from_the_target_tip` beside the spawn arrangement. Busy is one helper, not a new queue.
- D-4/D-5 settlement. Producer: `ResolveConflictedParentAsync` after one lease try, one fetch of `MergeTargetRef`, and `merge-base --is-ancestor`. Destination: the land request state plus one Merged or Conflicted event. Receipt is that state and event. Seed no parent session. The request `ReplyTo` is `Session` and `ParentSessionId` is null, so `LandNotificationPayload.Create` stores `DestinationUnavailable`. No `UserPrompt` is owed. Do not require a transcript.
- D-6 dead helper. Producer: `FailAndNotifyAsync`, calling `RecordUnresolvedAsync` after `FailAsync` returns and before the `SaveAsync` that follows it (`AgentTaskDispatcher.cs` around 4768). `FailAsync` already saves at around 8268, so Failed commits first. A crash between the two saves leaves the helper Failed and the warning unwritten. The sweep does not fail an already-Failed helper again, so a later sweep does not repair that window. The happy-path test does not kill the process between the saves. Do not claim the warning is atomic with Failed. This is the adopted call site, not a new seam. Destination: one owner Warning, one Conflicted event, and one `LandNotificationKind.Conflict` row. The helper's own `ReplyTo` is `None`, so the failure path does not enqueue a helper completion prompt. The drainer is unchanged. Substitute for a transcript: the notification row's `Kind`, `RequestId`, and `DestinationUnavailable` state. Already eligible: run the sweep a second time and the warning count stays 1. That is the sweep skipping an already-Failed helper. It is not a claim that `RecordUnresolvedAsync` itself is idempotent.

### Proves it works now

- V-1: a merge-carrying conflict spawns one child, records one Conflicted event, leaves `NeedsResolution`, leaves `LandRefused` at 0, leaves `LastReason` `merge_branch_needs_merge_role` and phase `Refused`, and leaves the remote target unchanged. Integration. The three C1637 methods. CP-2 expects 3 passed after S2. Unlisted red before S2: those three fail on child count 0 and a LandRefused terminal.
- V-2: `MergeRoleDetail` ends with `A Merge-role child is spawned for these paths.` The file list, the fast-forward sentence, and the `--start-ref` sentence stay inside `Text()` so the budget tests still see the tail after the cut. `Merge_role_detail_stays_under_its_bound_with_long_refs_shas_and_names` (both argument rows) and the two `Merge_role_list_*` methods. CP-3 expects 9 passed and CP-4 expects 2 passed after S2. Unlisted red before S2: the two argument rows fail and both witness methods fail. The other seven summary tests stay green.
- V-3: land-goal placement and goal text, with owner `RunnerId` `fixture-runner`. The four `LandConflictResolverSpawnTests` methods. CP-1 expects 4 passed, 0 failed after S2. Unlisted red after S1 and before S2: those four fail on workspace, runner, start ref, or goal text.
- V-4: supersede only when the fetched destination contains the reviewed SHA. `C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha` leaves the target unmoved, the owner Blocked, and the request `NeedsResolution`. `C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha` covers `P == R` (target tip is R) and `P^2 == R` (a merge of R). Both supersede, and the Merged event says the destination contains R. `a_finished_merge_delegate_unblocks_its_conflicted_parent` stays green, including on the red commit. CP-5 expects 3 passed after S3. Unlisted red before S3: 1 passed and 2 failed on that filter.
- V-5: classification inside those same two methods, so Min stays 3. Stays-open also holds a content edit (one path other than the index; Conflicted names P and says the next land needs a Review whose `ReviewedSourceSha` is P), an index-only diff (exactly `tests/derived-impact-index.json`; Conflicted does not ask for a new Review), and lease-miss, fetch-fail, and non-full-id arrangements (one Warning containing `merge_helper_containment_unconfirmed`, state stays `NeedsResolution`, no supersede). Put the content-edit "asks for a Review" assertion where it still passes when the index path is classified as a content edit, and put the index-only "does not ask" assertion on the index arrangement only.
- V-6: a dead Merge helper is Failed, the owner stays Blocked, the request stays `NeedsResolution` and pending, and the owner has one Warning whose detail contains `Merge helper`, the helper short id, `ended Failed`, and `stays NeedsResolution`, plus one Conflict notification for that request. `C2448_dead_session_merge_helper_writes_the_owner_land_warning`. CP-6 expects 1 passed after S4. Unlisted red before S4: 1 failed because the warning count is 0.
- V-7: `Index_only_conflict_lands_regenerated_bytes` still lands regenerated bytes and does not spawn. `Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict` still ends `rebase_conflict`. Both were green at this base (1 passed each) and stay green after S2. They are not red witnesses. `WorktreeDefaultCallerTests.CommitAndMergeStayOnOwnedCheckout` stays green and is not a row.

- V-8 (R1): a land child settled Succeeded through `OnTurnEndAsync` leaves the local target ref, the target checkout's HEAD, status and files unchanged, records no Conflicted event and spawns no grandchild; its kept-branch event says it never merges back. Then the containment gate decides: the rebase goal stays Blocked and `NeedsResolution` and its Conflicted text names P, `land_request_identity_conflict` and `--from-task`; the merge goal (`P^2 == R` pushed to the target) supersedes. CP-9 and CP-10 expect 1 passed each after R1. Red at 8ea483f4 (unlisted, through `build-slot`, and as checkpoint rows in a detached worktree): CP-9 fails on the local target ref, CP-10 on the child status Blocked (`Rebase onto master conflicted in 1 file(s).`).

The rewritten C1637 methods stop asserting LandRefused detail text. The many-conflicts method's bound moves to the Conflicted event: length `<= EventDetailBound` (3600), contains the first generated name, omits the last, and contains `... and 60 more` (`ManyConflicts` 80 minus 20). It still does not push.

Goal text is a containment check, not a full snapshot. `RebaseOntoTarget` contains `--force-with-lease` and the owner branch, omits `You are in the owner's worktree`, and uses `ReviewedSourceSha` when that id is full, otherwise `OriginalSourceSha`. `MergeReviewedTip` contains `git merge` and the reviewed SHA, pushes `git push origin HEAD:refs/heads/<target>` , and omits `--force-with-lease`. Its start ref is `TargetBeforeSha`. Merge-back keeps `Workspace.Shared`, null `RunnerId`, and `WorkingDirectory` equal to the owner worktree.

### Guards the regression

- R-1: a merge-carrying land no longer finishes with zero children and a LandRefused terminal. The containing C1637 method's child count is 1 and its LandRefused count is 0.
- R-2: the fixed tail is the new sentence. The summary method ends with `A Merge-role child is spawned for these paths.`
- R-3: many conflicts stay inside 3600 characters and do not push. The many-conflicts method's Conflicted detail length and the remote SHA.
- R-4: runner, workspace, null directory, `Target` mode, and the start SHA are copied only when a land goal is passed. The runner-copy method. Merge-back stays Shared.
- R-5: a linear land rebases from the reviewed SHA with `--force-with-lease`. A merge-carrying land merges from `TargetBeforeSha` and pushes the target without force. A linear branch over a target that contains merges stays `rebase_conflict`.
- R-6: supersede only when the fetched tip contains R and the pushed tip is Preserved (`P == R` or at least two parents and `P^2 == R`).
- R-7: index-only means the name-only diff is exactly `tests/derived-impact-index.json`. A linear index-only conflict still lands. Any other diff asks for a Review of P.
- R-8: the dead helper records the unresolved outcome and leaves the owner Blocked and the request `NeedsResolution`.
- R-9: a parent with no `CurrentLandRequestId` still becomes Succeeded. `a_finished_merge_delegate_unblocks_its_conflicted_parent`.
- R-11 (R1): settlement never rebases a land child onto, or advances, the local target, from either settlement caller. `C2448_rebase_land_child_settles_without_moving_the_local_target` and `C2448_merge_land_child_settles_without_moving_the_local_target`.
- R-10: a recovering request still returns before success. `C753_MergeHelperCannotMakeConflictedRecoveryOwnerLandable` keeps the owner Blocked. That method is outside the checkpoint table. Mutation runs it. Code's closed list does not.

### Guard inventory

- G-1: D-1 returns the conflict paths instead of an empty list. | PC-1
- G-2: D-1 does not also call `RefuseAsync`. | PC-2
- G-3: the fixed tail is the spawn sentence. | PC-3
- G-4: the many-conflicts Conflicted detail stays within `EventDetailBound`. | PC-4
- G-5: the conflict path does not push the target. | PC-5
- G-6: a land child copies the owner `RunnerId`, including `fixture-runner`. | PC-6
- G-7: a land child is `Workspace.Worktree`. | PC-7
- G-8: a land child's `WorkingDirectory` is null. | PC-8
- G-9: a land child requests `RequestedWorktreeBaseMode.Target`. | PC-9
- G-10: a land child's `WorktreeBaseRequestedRef` is the goal start SHA. | PC-10
- G-11: merge-back without a land goal stays Shared. | PC-11
- G-12: the linear goal omits the owner's-worktree sentence. | PC-12
- G-13: the linear start ref is the reviewed SHA, not `TargetBeforeSha`. | PC-13
- G-14: the linear push keeps `--force-with-lease` and the owner branch. | PC-14
- G-15: the merge goal omits `--force-with-lease`. | PC-15
- G-16: the merge start ref is `TargetBeforeSha`. | PC-16
- G-17: the merge goal contains `git merge`, the reviewed SHA, and `HEAD:refs/heads/` plus the target. | PC-17
- G-18: the merge-carrying owner is Blocked and the request is `NeedsResolution`. | PC-18
- G-19: at the task cap the child is null and the stage reference is `merge task cap reached`. | PC-19
- G-20: a linear branch over a target with merges stays `rebase_conflict`. | PC-20
- G-21: an uncontained target does not supersede. | PC-21
- G-22: a contained Preserved tip does supersede. | PC-22
- G-23: a missed lease does not supersede. | PC-23
- G-24: a failed fetch does not supersede. | PC-24
- G-25: a non-full R does not supersede. | PC-25
- G-26: `P == R` is Preserved even with one parent. | PC-26
- G-27: `P^2 == R` with at least two parents is Preserved. | PC-27
- G-28: the index path is the only index-only diff. | PC-28
- G-29: a one-file content edit is not treated as index-only. | PC-29
- G-30: linear index-only still resolves inside the land. | PC-30
- G-31: `FailAndNotifyAsync` calls `RecordUnresolvedAsync`. | PC-31
- G-32: that call leaves the request `NeedsResolution`. | PC-32
- G-33: that call leaves the owner Blocked. | PC-33
- G-34: a parent with no current request still succeeds. | PC-34
- G-35: the recovering-request early return stays. | PC-35

D-7 adds no guard. The diff does not change `RepositoryVerificationWindows.Inspect` or the protocol comment around the verification-window marker. Zero PCs for that exclusion.

### Positive controls

Classification is `higher-tier-required` until the green commit binds file and line. SourceLanding Mutation then runs each control method-scoped, `/*/*/Class/ExactMethod`: one compiling defect, red at the named assertion (1 failed), restore, green (1 passed). Baseline before the defect is 1 passed. Code runs the checkpoint V/R rows. Review judges the pre-land diff. TestDesign does not run these controls. Each control is one variant. Order the assertions so the named defect fails that assertion and the sibling arrangement in the same method still passes.

- PC-1: restore the empty conflict list for `merge_branch_needs_merge_role`. `C1637_merge_branch_containing_target_refuses_with_merge_role_path_and_spawns_no_resolver` child count is not 1.
- PC-2: call `RefuseAsync` as well as the spawn. Same method, LandRefused count is not 0.
- PC-3: leave the tail `No rebase resolver was spawned.` `Merge_role_detail_stays_under_its_bound_with_long_refs_shas_and_names` does not end with the new sentence. The witness methods see the same tail and are not extra controls.
- PC-4: in `MergeRoleDetail`, drop the fixed-text term from the list budget (pass `ConflictListMaxLength` to `ConflictFileSummary`). `Merge_role_list_budget_leaves_room_for_the_fixed_text` does not contain ` more. `: the hard cut eats the list's count suffix and the push sentence. (Review r1: the many-conflicts Conflicted text now comes from `MergeRoleDetail`, and 20 names of 72 characters stay under 3600 with or without a cut, so the earlier many-conflicts oracle could not go red.) The sibling CP-4 method is not a second control.
- PC-5: push the target from that conflict path. Same method, remote `rev-parse` is not the pre-land target SHA.
- PC-6: leave `RunnerId` unset. `C2448_merge_child_copies_the_owner_runner_and_is_a_worktree` `RunnerId` is not `fixture-runner`.
- PC-7: leave `Workspace` Shared. Same method, `Workspace` is not `Worktree`.
- PC-8: leave `WorkingDirectory` as the owner path. Same method, it is not null.
- PC-9: leave `RequestedWorktreeBaseMode` at `Auto`. Same method, it is not `Target`.
- PC-10: leave `WorktreeBaseRequestedRef` null. Same method, it is not the start SHA.
- PC-11: apply the land-goal shape when the land goal is null. `C2448_merge_back_child_stays_shared` `Workspace` is not `Shared`.
- PC-12: put `You are in the owner's worktree` back into the linear goal. `C2448_linear_land_child_rebases_from_the_reviewed_sha` contains that sentence.
- PC-13: use `TargetBeforeSha` as the linear start ref. Same method, `WorktreeBaseRequestedRef` is not the reviewed SHA.
- PC-14: drop `--force-with-lease` from the linear push. Same method, the goal lacks `--force-with-lease` or the owner branch.
- PC-15: keep `--force-with-lease` on the merge goal. `C2448_merge_carrying_land_child_merges_from_the_target_tip` contains `--force-with-lease`.
- PC-16: use the reviewed SHA as the merge start ref. Same method, `WorktreeBaseRequestedRef` is not `TargetBeforeSha`.
- PC-17: omit `git merge` and the reviewed SHA. Same method, the goal lacks `git merge`, the reviewed SHA, or `HEAD:refs/heads/` plus the target.
- PC-18: skip Blocked / `NeedsResolution` on the merge-carrying owner. Same method, status is not Blocked or state is not `NeedsResolution`.
- PC-19: still spawn when siblings are at the cap. The cap arrangement's child is not null, or the Rebase stage reference is not `merge task cap reached`. The spawn arrangement in the same method still has one child.
- PC-20: classify the linear-over-merges case as `merge_branch_needs_merge_role`. `Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict` `LastReason` is not `rebase_conflict`.
- PC-21: always supersede. The stays-open unmoved-target arrangement's state is not `NeedsResolution`.
- PC-22: never supersede. The superseded method's state is not `Superseded`.
- PC-23: supersede when the lease is not acquired. The lease-miss arrangement lacks `merge_helper_containment_unconfirmed` or its state is not `NeedsResolution`.
- PC-24: supersede when the fetch fails. The fetch-fail arrangement, same oracle.
- PC-25: supersede when R is not a full id. The non-full-id arrangement, same oracle.
- PC-26: require two parents, so `P == R` does not supersede. The `P == R` arrangement's state is not `Superseded`. The `P^2 == R` arrangement still supersedes.
- PC-27: count only `P == R`, so `P^2 == R` does not supersede. The merge arrangement's state is not `Superseded`. The `P == R` arrangement still supersedes.
- PC-28: make `IsOnlyIndex` false for the index path. The index-only arrangement asks for a new Review. The content-edit arrangement still asks.
- PC-29: treat any one-path diff as index-only. The one-file content-edit arrangement does not contain the Review sentence. The index arrangement still passes.
- PC-30: make `TryResolveIndexOnly` return default for a linear index-only conflict. `Index_only_conflict_lands_regenerated_bytes` publication is not `Landed`, or `regenerator.Calls` is not 1. Method-scoped so the sibling refusal test is not in the mutation run.
- PC-31: omit the `RecordUnresolvedAsync` call. `C2448_dead_session_merge_helper_writes_the_owner_land_warning` warning count is 0.
- PC-32: set the request `Superseded`. Same method, state is not `NeedsResolution`.
- PC-33: set the owner Failed. Same method, status is not Blocked.
- PC-34: return before Succeeded when `CurrentLandRequestId` is null. `a_finished_merge_delegate_unblocks_its_conflicted_parent` parent status is not Succeeded. This method is in CP-5.
- PC-36 (R1): delete the `IsLandResolverChild` guard in `MergeBackAsync`. `C2448_rebase_land_child_settles_without_moving_the_local_target` local target ref moves; `C2448_merge_land_child_settles_without_moving_the_local_target` child status is Blocked. Either method alone is the control; both are CP rows.
- PC-37 (R1): make `IsLandResolverChild` return false. `C2448_merge_child_copies_the_owner_runner_and_is_a_worktree` fails at the predicate assertion.
- PC-38 (R1): drop the recovery sentence from `MergeHelperContainment.Describe`. `C2448_rebase_land_child_settles_without_moving_the_local_target` Conflicted text lacks `land_request_identity_conflict`.
- PC-35: delete the recovering-request early return. `C753_MergeHelperCannotMakeConflictedRecoveryOwnerLandable` owner status is not Blocked. This method is not a checkpoint row.

### Out of scope

D-7's verification-window marker, startup readiness, `PtyAgentRunner.KillAsync`, the dead-session grace, ref-only composition, git process start, the temp-family registry, notification delivery, and `AgentSessionService`. CARD-2445 stays out. No new PC for a branch this diff does not add.

`scripts/antiphon impacted-classes` may select `land-notification`, `dispatcher-ref-only-composition`, `server-git-start-sites`, and `temp-family-registry` because those globs name edited files. This card does not change notification delivery, ref-only composition, git process start, or the temp-family literal. Those rows are not the Code selection. Ordinary Code scope is the checkpoint table. A Merge runs `scripts/antiphon impacted-classes --range <base>..<tip>`.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget.

- `DelegationWorktreeTests` (three methods in `DelegationWorktreeMergeBranchLandTests.cs`; the filter class name is `DelegationWorktreeTests`)
- `LandConflictFileSummaryTests` (one parameterized tail method, two executed rows)
- `LandMergeBranchWitnessTests` (two tail methods; the linear-over-merges method is not edited)
- `AgentTaskReplyIntegrationTests` (two methods added; R1 adds two more in `AgentTaskReplyIntegrationTests.C2448LandChildSettlement.cs`)
- `DelegationDispatchRecoveryBoundaryTests` (one method added)
- New class `tests/Antiphon.Tests/Application/LandConflictResolverSpawnTests.cs`

`LandGeneratedArtifactTests` and `WorktreeDefaultCallerTests` are not edited.

### Cost

Ordinary V/R floor is the sum of `EstimatedMinutes`: 30+4+3+3+29+26+5+3 = 103 minutes. Derived total is `max(30, 2*103+10)` = 216 minutes. No `totalTimeoutOverrideReason`.

Row walls behind those minutes, n=1 at the SHA above. CP-2 is 2x of 95s (4). CP-4 is 2x of 74s (3). CP-8 is 2x of 85s (3). CP-7 is 2x of 137s (5). CP-3 reuses the build, and its tests are the sub-22ms summary bodies, so its wall proxy is M-4's 74s no-build host (3). CP-1's proxy wall is the 807s build row minus 5s of summary tests plus about 73s of new bodies (15s, 13s, 30s, 15s from the sweep, index-land, and reply neighbors). 2x of that 875s proxy is 30 minutes, which is the row cap. CP-6's proxy is the 756s fresh compile plus the 14.2s sweep body; 2x is 26. CP-5's proxy is 756s plus about 90s for the measured 10.6s settlement and the extra arrangements; 2x is 29. New-method bodies are proxied from those neighbors and labelled as such.

R1 adds CP-9 and CP-10 (30+3 = 33 minutes) and PC-36 to PC-38; the floor and PC counts below are the pre-R1 figures.

PC floor, Mutation, method-scoped and unbatched. 35 controls, each a red build-and-run and a green build-and-run. 70 cycles times the measured 807s build row (about 13 minutes, test host included) is about 910 minutes. Together with the ordinary 103 minutes, about 1013 minutes. CP-2 executed 3 methods. The reply and recovery neighbors were one method each (119s and 104s). A whole-class run of those classes was not measured, so the minutes saved by method scope have no figure. The saving is not zero.

R10. The containing C1637 method, in `DelegationWorktreeMergeBranchLandTests.cs`, starts on the order of 15 git processes in the test body before `RunAsync` (bare init, commits, pushes, merge, merge-base) plus `CreateForTaskAsync` and the land protocol's own git. The behind and many-conflicts methods are the same family. The two direct spawn methods start zero git. Each reply arrangement is a scratch repo of the same shape as `a_finished_merge_delegate_unblocks_its_conflicted_parent` (body 10.6s) plus one fetch and one `merge-base --is-ancestor` inside the product. The dead-session method adds no git family. Count those as the recipe. Do not assert exact command text. Real git stays because containment is `merge-base --is-ancestor`, the class diff is `git diff --name-only`, and the existing land witnesses already use `ScratchGitRepo`. No sleeps. Pass and fail do not depend on host speed. No seam is missing that would need a new production design: the two-save window is recorded above and the tests assert the committed happy path.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2448/` | spawn | `/*/Antiphon.Tests.Application/LandConflictResolverSpawnTests/*` | V-3, R-4, R-5 | 4 passed, 0 failed | 4 | 30 |
| CP-2 | S2 | CP-1 | c1637 | `/*/Antiphon.Tests.Application/DelegationWorktreeTests/(C1637_merge_branch_containing_target*)\|(C1637_merge_branch_behind_target*)\|(C1637_merge_branch_with_many_long_conflicts*)` | V-1, R-1, R-3 | 3 passed, 0 failed | 3 | 4 |
| CP-3 | S2 | CP-1 | detail-tail | `/*/Antiphon.Tests.Application/LandConflictFileSummaryTests/*` | V-2, R-2 | 9 passed, 0 failed | 9 | 3 |
| CP-4 | S2 | CP-1 | detail-tail-witness | `/*/Antiphon.Tests.Application/LandMergeBranchWitnessTests/(Merge_role_list_budget_leaves_room_for_the_fixed_text*)\|(Merge_role_list_keeps_its_count_when_the_fixed_text_is_over_budget*)` | V-2, R-2 | 2 passed, 0 failed | 2 | 3 |
| CP-5 | S3 | `tests/Antiphon.Tests -> bin-c2448-s3/` | containment | `/*/Antiphon.Tests.Application/AgentTaskReplyIntegrationTests/(a_finished_merge_delegate_unblocks_its_conflicted_parent*)\|(C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha*)\|(C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha*)` | V-4, V-5, R-6, R-7, R-9 | 3 passed, 0 failed | 3 | 29 |
| CP-6 | S4 | `tests/Antiphon.Tests -> bin-c2448-s4/` | dead-helper | `/*/Antiphon.Tests.Application/DelegationDispatchRecoveryBoundaryTests/C2448_dead_session_merge_helper_writes_the_owner_land_warning*` | V-6, R-8 | 1 passed, 0 failed | 1 | 26 |
| CP-7 | S2 | CP-1 | index-regen | `/*/Antiphon.Tests.Application/LandGeneratedArtifactTests/Index_only_conflict_lands_regenerated_bytes` | V-7, R-7 | 1 passed, 0 failed | 1 | 5 |
| CP-8 | S2 | CP-1 | linear-over-merges | `/*/Antiphon.Tests.Application/LandMergeBranchWitnessTests/Linear_branch_over_a_target_with_merges_still_gets_rebase_conflict` | V-7, R-5 | 1 passed, 0 failed | 1 | 3 |
| CP-9 | R1 | `tests/Antiphon.Tests -> bin-c2448-r1/` | land-child-rebase | `/*/Antiphon.Tests.Application/AgentTaskReplyIntegrationTests/C2448_rebase_land_child_settles_without_moving_the_local_target` | V-8, R-11 | 1 passed, 0 failed | 1 | 30 |
| CP-10 | R1 | CP-9 | land-child-merge | `/*/Antiphon.Tests.Application/AgentTaskReplyIntegrationTests/C2448_merge_land_child_settles_without_moving_the_local_target` | V-8, R-11 | 1 passed, 0 failed | 1 | 3 |

R1 (Review r1 D-1 repair) reruns, at its committed tip, CP-9 and CP-10 plus the rows whose inputs it touched: CP-1 (spawn test and `AgentTaskService`), CP-2 (`DelegationWorktreeService` kept-branch text) and CP-5 (`AgentTaskReplyService`, `MergeHelperContainment`). Those reruns reuse the one CP-9 build (`bin-c2448-r1/`, same committed tip) with `--no-build`, so R1 has one isolated build. CP-3, CP-4, CP-6, CP-7 and CP-8 are unchanged inputs and keep their r1-validated receipts.
