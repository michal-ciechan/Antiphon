# Land conflict resolver: what the land path does today

CARD-2448. Confirmed from the landing protocol, the live rows for tasks `e4ea0429` and `70d5308b` / `fa26eb63`, and the Merge-role text in `docs/release-gates.md`. No fix is implemented.

## Current behaviour

1. A plain land rebases the reviewed tip onto the observed target in a land worktree (`AgentTaskLandingProtocol.cs:278-279`). It does not merge.
2. A linear rebase that stops with unmerged paths aborts, returns reason `rebase_conflict` and those paths (`:316-318`), and `AgentTaskLandService` (`:765-804`) blocks the owner and spawns a child titled `Resolve merge conflict: …`.
3. A branch with any merge commit in `target..source` (`rev-list --min-parents=2`, `:1289-1294`) that conflicts takes reason `merge_branch_needs_merge_role` and returns an empty conflict list (`:309-314`). The land service therefore does not spawn. The refusal ends with `No rebase resolver was spawned.` (`MergeRoleDetail`, `:1325-1338`). The request completes Refused; the owner stays Succeeded.
4. The only conflict the land resolves itself is a linear branch whose only unmerged path is `tests/derived-impact-index.json` (`:286-302`, `:1066-1078`). A merge-carrying branch skips that regen even for an index-only conflict.
5. The auto child is Worker / Merge, Workspace Shared, `WorkingDirectory` = the owner's stored worktree path, `RunnerId` left null (`AgentTaskService.CreateMergeTaskAsync`, `:4313-4406`). Null is displayed as `desktop` (`RunnerRequestIntent.DisplayRunnerId`, `:56-57`). A runner-bound task must be Worktree (`AgentTaskService.cs:1511`), so this child cannot inherit `server2` without a workspace change.
6. Kind and level come from the Merge complexity walk at `Delegation:DefaultComplexity` (Medium), not from the role-policy comment. Live `GET /api/complexity-chains` Merge/Medium (updated 2026-12-09T13:21:22Z, token `f316c19b-1590-40ea-8d42-0db19ce6ad42`) is Grok High `grok-4.7`, then ClaudeCode High `opus`. Legacy when pins are absent is ClaudeCode plus role-policy High (`DelegationSettings.cs:418-421`, `CreateMergeTaskAsync:4341-4342`).
7. The land-path goal rebases the owner branch and `git push --force-with-lease` of that branch only (`:4355-4364`). It does not push the target. The old merge-back goal, used only when `landingTarget` is null, does push the target (`:4365-4379`).
8. Helper success marks the blocked owner Succeeded and supersedes a pending `NeedsResolution` request with `RecoveryMode.None` (`AgentTaskReplyService.ResolveConflictedParentAsync`, `:2606-2647`). It does not open a new land. Helper failure through settlement records that the request stays `NeedsResolution` (`MergeHelperOutcome.cs:14-27`). The dead-session sweep (`AgentTaskDispatcher.FailAndNotifyAsync`) does not call that recorder.
9. Evidence-backed land requires `ReviewedSourceSha == expectedSourceSha` (`LandApproval.cs:112-113`, `review_evidence_sha_mismatch`). `docs/release-gates.md:46-61` says the Merge role starts at the target tip, `git merge`s the source, and fast-forwards the target. An ordinary land cannot produce that merge commit (`:60-61`). The refusal text says a rebased linear successor needs a new Review.
10. The repository mutation lease (`landing.lock`, purpose `land`) is held for the git phases. Production `SupportsVerificationWindows` is true (`RepositoryMutationLease.cs:21`). Verification releases that lock (`AgentTaskLandService.cs:725-749`) but the verification-window marker still refuses other acquires for the whole build (`RepositoryVerificationWindows.Inspect`, `:48-84`). A prepared runner launch takes no lease (`AgentTaskDispatcher.cs:5617-5626`). A busy land returns Held and is retried every `LandSweepSeconds` (default 5, `DelegationSettings.cs:714`) after yielding at most `LandYieldToDispatchMaxSeconds` (default 90, `:825`). Remote prep may hold the lock up to `RemotePrepPushBudgetMinutes` (default 20, `:789`).

## (a) Rebase conflict — task 70d5308b

Owner `70d5308b-55ce-4a1e-be2e-1319e3946463`, Debug, Worktree, `runnerId=server2` explicit, branch `feat/card-task-70d5308b`, desktop path `C:\Antiphon\worktrees\card-task-70d5308b`. Land request `aeddd6b6-ff32-4060-90a9-8be23fa4c544` requested 2026-12-14T06:04:15.365Z, started 06:04:39.560Z, operation `240daec2-ae8b-4fb3-b36e-ccc68441ef11`.

Phase Refused, reason `rebase_conflict`, source and reviewed SHA `64092a18df6d560bc6b242380b06f489b3fc071c`, destination `refs/heads/master`, `approvalKind=ExplicitCaller`, `reviewEvidenceId=null`. Conflicted event 06:04:53.064Z names `tests/Antiphon.Tests/Application/BootStallDetectionTests.cs`, `ReceiptFailureDeliveryTests.cs`, `ReceiptScanDestinationIntegrationTests.cs`, and `tests/Antiphon.Tests/TestHelpers/CodexStartupDeliveryWorker.cs`. Request state is still `NeedsResolution`. Owner status is Blocked, failure `Landing rebase conflicted.`

Child `fa26eb63-a6a5-4159-b031-1bc446bbd0f5` created 06:04:52.984Z. Created detail: `Spawned by the server to resolve 4 conflicted file(s) from task 70d5308b.` Warning on the same stamp: `skipped opus (already chose an earlier candidate)`. Summary: role Merge, kind Worker, agentKind Grok, modelLevel High, complexity Medium, workspace Shared, runnerId `desktop` (stored null), `runnerSelectionSource=null`, working directory the owner's desktop worktree. Dispatched 06:05:28.839Z to `task-fa26eb63` (`grok-4.7`) in that directory. Session `b2fa170e-7084-424c-b456-1dcbfc74ddf0` ended 06:05:32.194Z (about 3.4s after dispatch). The task Failed 06:08:39.471Z: `Session died before the task settled: its session is Failed (Process exited (KilledByRequest, code 1). …`. The pool agent row is already gone (`GET /api/agents/3749b847-c263-4b38-9dc2-d3ed7c922fd7` is 404), so the Grok startup-capture reason was not recovered. The owner's event list has no `Merge helper fa26eb63 ended` warning. The request is still `NeedsResolution`.

That kill stamp is what Windows `PtyAgentRunner.KillAsync` writes before it kills (`src/Antiphon.Agents.Pty/PtyAgentRunner.cs:606`). Launch cleanup calls it from the startup catch (`AgentSessionService.cs:788-799`) after `WaitForReadyOrThrowAsync` throws (`:2937-2943`). Grok readiness returns false on a second snapshot fault with no extra delay (`GrokStartupReadiness.cs:353-356`). CARD-2445 records the same `KilledByRequest` text and a roughly three-and-a-half-minute reconciler delay when a Claude startup snapshot read is refused by the shared runner limiter. This session matches that timing. It does not, by itself, prove the limiter was the fault: the capture file is gone.

## (b) Branch carrying merge commits — task e4ea0429, tip 9ef31477

Owner `e4ea0429-646f-44d7-a41a-ec9774e8b32c`, Code, Worktree, `runnerId=server2`, branch `feat/card-task-e4ea0429`. Tip `9ef31477589a3aa660a712c9f1ddd6182f35a06c` (`chore(CARD-2188): regenerate the derived impact index for S3`). The branch history contains merge commits, including `933d3840ce` (`Merge origin/master into feat/card-task-e4ea0429`) and `369893eec0` (`Merge master e732e40f1b into the CARD-2188 S3 merge`).

Land request `c3dc577e-a767-4aa5-be54-dc24c4d1a70f` requested 2026-12-14T06:04:14.421Z, started 06:04:14.791Z, LandRefused 06:04:29.289Z. Operation `7db9c462-32f5-452f-b47b-685d1b0ec7b2`, phase Refused, reason `merge_branch_needs_merge_role`, same source and reviewed SHA, `approvalKind=ExplicitCaller`, `reviewEvidenceId=null`. The refusal text is:

`refs/heads/feat/card-task-e4ea0429 carries merge commits; a plain land rebases and flattens them, and that rebase conflicted in docs/features/012-review-engine/getting-started.md, tests/checkpoint-retired-selections.json. Integrate it through a Merge-role task dispatched with --start-ref 832af806d737a266bf30aaed0ca60f6b331cc48c that runs git merge 9ef31477589a3aa660a712c9f1ddd6182f35a06c and pushes HEAD:refs/heads/master (docs/release-gates.md, Merge role). A rebased linear successor is a new SHA and needs a new Review before land. No rebase resolver was spawned.`

Request state is Completed. Owner status stayed Succeeded. `childCount` is 0. No Conflicted event.

The orchestrator then dispatched by hand. `1fe54557` (Debug, ClaudeCode High, server2 explicit, later Canceled) was told `git merge origin/master` and that merge-tree showed only `tests/derived-impact-index.json`. `e8f9279d` (Merge, ClaudeCode High, server2 explicit, Worktree, still Dispatched at read time, created 06:13:46Z) was told to `git merge 9ef31477589a…` from a worktree started at origin/master and not to rebase. Those are the release-gates shape. They are not children of `e4ea0429`.

The land's unmerged paths and that merge-tree note are different commands. The land records `git diff --name-only --diff-filter=U` after `git rebase <target>` (`AgentTaskLandingProtocol.cs:279-285`). It does not record a merge-tree.

## Lease timing on these two lands

Neither land waited 5–30 minutes.

| Land | Requested | Started (lock admitted) | Terminal git result | Held |
|---|---|---|---|---|
| e4ea0429 | 06:04:14.421Z | 06:04:14.791Z | refused 06:04:29.289Z | ~15s |
| 70d5308b | 06:04:15.365Z | 06:04:39.560Z | conflicted 06:04:53.064Z | ~14s |

`70d5308b` started 10s after `e4ea0429` released the lock. Both stopped at the rebase, before verification, so they never opened a verification window.

The 06:19:54Z LandAged note on `70d5308b` names repository lease owner `f6feb2bae900461fb1d1d9260b32a786` purpose `dispatch`. That task (`native windows rerun of the rc29 repaired classes`, desktop because `platform_match`) was created 06:18:50Z and its worktree-created dispatch is 06:19:35Z. The lock hold is the worktree cut, on the order of a minute, and it happened after this land was already `NeedsResolution`. It is not why these two lands started.

A later land can still sit for minutes because a live verification window fences `TryAcquire` until the build finishes, and remote prep may hold the lock for up to its 20 minute budget. The waiting land does not block the sweep inside the acquire. It records Held and the sweep retries. Conflict detection itself is inside the lock and, on these two rows, took about 15 seconds. The build, the runner mirror launch of an already prepared task, and the resolver session are outside that lock. The window marker is what keeps the next land out during the build.

## How a resolver result feeds the original land

Linear conflict: the owner is Blocked and the request stays `NeedsResolution` bound to the reviewed SHA. The child is told the server will land only after an explicit request for the newly reviewed branch. Success of that child, if it ever reaches reply settlement, supersedes the request and sets the owner Succeeded without a push of master and without a new land. Failure through the dead-session sweep, as with `fa26eb63`, leaves `NeedsResolution` and writes no helper-ended warning on the owner.

Merge-carrying conflict: there is no child. The completed refusal tells a person to dispatch a Merge-role task with `--start-ref <target tip>` that merges the reviewed SHA and pushes the target. That push is a merge commit whose second parent is the reviewed SHA. It is the path `docs/release-gates.md` already specifies, and it is outside the land.

## Reviewed-SHA rule

Both of today's lands are `ExplicitCaller` with no review-evidence id, so admission did not call `LoadUsableEvidenceAsync`. The refusal text still states the rule the evidence path enforces: a rebased successor is a new SHA and needs a new Review. `LandApproval` rejects evidence whose `ReviewedSourceSha` differs (`review_evidence_sha_mismatch`).

The in-land index regen is the existing exception, and only when the branch is linear and the index is the only conflict. The rebased head then becomes the published SHA of the same operation. A merge-carrying branch does not get that exception.

A content conflict (`getting-started.md` on `e4ea0429`, the four test files on `70d5308b`) changes reviewed content if someone edits it during a rebase. Reusing the old review for that new tip is what the SHA check is there to stop. A Merge-role publish that merges the reviewed tip unchanged does not replace that tip. The reviewed SHA remains a parent of the merge commit.

`ResolveConflictedParentAsync` is the other risk. A land-path helper that only force-with-leases the task branch, then reports success, closes the land as Succeeded and Superseded. Master does not contain the work, and no new review was required.

## Not done, noted

Smallest change that matches the card, not implemented: on `merge_branch_needs_merge_role` pass the conflict files through and spawn the same Merge child instead of returning an empty list; set that child's `RunnerId` from the owner and `Workspace=Worktree` so dispatch places it on the owner's runner; give a merge-carrying branch the release-gates goal (start at the target, `git merge` the reviewed SHA, push the target) and keep the rebase goal only for a linear conflict; do not let helper success supersede the land unless the target actually contains the result; let an index-only successor keep today's in-land regen, and require a new Review before any land of a tip whose diff from `ReviewedSourceSha` is not that generated file. Kind stays the Merge/Medium chain (Grok High, ClaudeCode High as the next candidate); the legacy no-pin pair is already ClaudeCode High.
