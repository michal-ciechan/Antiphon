# CARD-2619 plan: a land child's goal push step overrides git-common's branch rules

Card: CARD-2619 (found by Review 105e245e of CARD-2583). Plan task f6859949, branch `feat/card-task-f6859949`, base `80fb1a7ea50725e9aff11c440528bcd7b5274c21`, master checked at `fabd674622`.
KEEP IT SIMPLE (CARD-2590): one brief line, one structured flag, one slice.

## Recheck: is it still broken on master?

| Symptom | State on master | Evidence |
|---|---|---|
| S0. The land helper obeyed the brief's "Do NOT commit or push" closing line over goal step 4 (task b14666bc, CARD-2526 land, 2026-12-19 22:34Z) | **Fixed on master by CARD-2583** `a4fa3b77424cbc28abd6add5942969b52bc6e6c5`. **Not on production.** | b14666bc's row is Merge, Worktree, parent set, `requestedWorktreeBaseMode=Target`, `worktreeBaseRequestedRef=a093d6c6…`, `commitOnSettle=Never`, so it matches `AgentTaskService.IsLandResolverChild` (`server/Application/Services/AgentTaskService.cs:4523-4525`). On master that row now gets `LandResolverPublishLine` (`server/Application/Services/DelegationReportFormatter.cs:147-150`, chosen at `:296-297`) and not `DoNotCommitLine` (`:299`). The production server reports `/api/version` = `8f8c2f3ad`, and `git merge-base --is-ancestor a4fa3b7742 8f8c2f3ad` is false. So b14666bc ran on a server without CARD-2583. |
| S1. Land children still get git-common's generic branch rules, which contradict the goal (the card's main ask) | **Still open** | `InstructionBundles.ForDelegate` (`server/Application/Services/InstructionBundles.cs:240-273`) decides from kind and role only. Merge is not a stage, so the result is `[DelegateBasics]`. `server/Bundles/delegate-basics.md:26` expands `{{GIT-COMMON}}`. `server/Bundles/Fragments/git-common.md` says: "Use only the assigned branch … never create, rename or switch branches", "push … `HEAD:refs/heads/<branch>`", "Never rebase, amend, reset or force-push a pushed commit", and "INVARIANTS (stage rules may narrow, never widen)". delegate-basics.md:24 says "Push unless … CommitOnSettle Never", and every land child is `CommitOnSettle=Never` (`AgentTaskService.cs:4487`). The goal (`LandResolverGoalText`, `AgentTaskService.cs:4537-4583`) requires "start a new branch at the new tip" plus `git push origin HEAD:refs/heads/{target}` (merge), or a rebase plus `--force-with-lease` on the owner branch (rebase). The brief has no line that settles the conflict. |
| S2. `unpublishedLandChild` is keyed on a text prefix (secondary, cosmetic) | **Still open** | `AgentTaskReplyService.cs:1202-1203` tests `failureReason?.StartsWith(MergeHelperContainment.UnpublishedCode)`. A `failed` verdict's reason is the report's first line (`AgentTaskReplyService.cs:4133-4137`, `FirstLine(body)`). So a land child that reports `failed` with a first line starting `merge_helper_unpublished` gets the event-detail (`:1275`) and caller-warning (`:1473`) treatment meant for the server's own verdict (`:4130`). |

Not related: CARD-2584 (phone-home KillGeneration retry) and CARD-2618 (launch retry on a server-gate refusal) are both on master and touch launch and stop, not briefs. Neither changes S1 or S2.

**The card stays open for S1 and S2.** S0 needs no new code. It needs CARD-2583 on the production rc (D-3).

## Root cause

The server builds a delegate's instructions from two independent sources:

1. The system-prompt bundles: `ForDelegate(kind, role)`, decided by role and blind to task shape.
2. The per-task brief: `DelegationReportFormatter.BuildBrief`, aware of task shape.

CARD-2583 fixed the brief's own closing line for land children. The generic bundle text still forbids exactly what the land goal orders, and git-common says nothing may widen it. No brief line names the override, so a careful helper can stop on the contradiction (CARD-2554 Merge helper 50dc8285) or obey the stricter generic rule.

## Ground truth (card assumption vs code)

| Card assumes | Code on master |
|---|---|
| Land children receive delegate-basics with git-common | True: `InstructionBundles.cs:266-269`, `delegate-basics.md:26` |
| A rebase goal needs force-with-lease on the owner branch, and a merge goal starts a new branch | True: `AgentTaskService.cs:4559-4560` (merge: "start a new branch at the new tip") and `:4574-4575` (rebase: `--force-with-lease=refs/heads/{branch}:…`) |
| CARD-2583 settles an unpublished done as Failed | True: `AgentTaskReplyService.cs:4130-4131` via `MergeHelperContainment.Unpublished` (`MergeHelperContainment.cs:92-104`) |
| The override can be scoped to land children only | True: `IsLandResolverChild` excludes a hand-made Merge Worktree row with no start ref (CARD-2472) and the Shared reply-path merge-back child. The brief branch at `DelegationReportFormatter.cs:296` already uses it. |
| (not stated) The runner branch contract also contradicts the goal | Not reached: that block requires `CommitOnSettle != Never` (`DelegationReportFormatter.cs:224-225`), and land children are always Never. `C2583_land_resolver_brief_has_one_publication_contract(true)` pins its absence. |
| (not stated) The b14666bc failure is the same defect | No: that was S0, already fixed on master but not deployed |

## Decisions

- **D-1 Where the override lives. Recommended: one new brief constant, `LandResolverGitOverrideLine`, emitted right after `LandResolverPublishLine` in the same `IsLandResolverChild` branch (`DelegationReportFormatter.cs:296-297`).**
  - Why: it reuses the exact land-child predicate CARD-2583 chose, touches no bundle or fragment, and leaves every other role's prompt unchanged.
  - Why it works: b14666bc shows helpers follow the brief's server line over generic text.
  - Rejected (a): a land-child variant of git-common. `ForDelegate` and the composer key on kind and role, not task shape. A Merge-role Worktree task that is not a land child would get it too, unless the task row is threaded through composition, which means a new fragment, version stamps and drift tests.
  - Rejected (b): an exception bullet in delegate-basics, modelled on the SourceLanding one. It changes every delegate's system prompt and its version stamp, and it eats launch-argument budget (CARD-2274), all for one task shape.
  - Rejected (c): folding the sentence into `LandResolverPublishLine`. Workable, but a separate constant gives the red-first test a clean witness and keeps CARD-2583's pin intact.
- **D-2 Exact text (Code may tighten wording, not scope). Recommended:**
  > "For this task only, the goal's branch and push steps override the generic git rules in delegate-basics and git-common: start the branch the goal names, rebase when it says rebase, and push exactly the ref and lease it names (a plain fast-forward of the target, or --force-with-lease on the owner branch), although those rules say use only the assigned branch, push HEAD:refs/heads/<branch>, never create branches, never rebase or force-push, and do not push under CommitOnSettle Never. This override comes from the server, not a stage rule. Every other git-common rule still applies, and you never force-push the target."
  - It names each conflicting rule, so the helper cannot read the conflict as unresolved.
  - It answers git-common's "never widen" directly.
  - It keeps the target's no-force rule, so a fast-forward-only target is never forced.
- **D-3 S0 on production. Recommended: no code here. The orchestrator ports CARD-2583 (`c0e1ee966b`, `a4fa3b7742`, `26127fe372`; drop the plan doc per the rc-cherry-pick memory) onto the current rc, or waits for the next rc cut.**
  - Until then every server2 land child keeps the "Do NOT commit or push" line, whatever this card ships.
  - Rejected: re-implementing it here, which would duplicate a landed fix.
- **D-4 S2 structured flag. Recommended: include it in the same slice.**
  - Add `bool UnpublishedLandChild` to the private `RemotePreparation` holder (`AgentTaskReplyService.cs:2411-2414`). The classifier already receives that object as `remote` (`:4075`).
  - Set it where the server's own verdict is produced (`:4130`).
  - Read it at `:1202` instead of `StartsWith`.
  - Why: three lines, no schema or DTO change.
  - Rejected (a): a new `AgentTaskFailureCode` value. It is persisted and public (DTO and client), so it needs a migration review for a cosmetic fix.
  - Rejected (b): deferring to a follow-up card. The fix is tiny, the code area is the same, and the red test is cheap.
- **D-5 No change to the Shared merge-back seat line (`DelegationReportFormatter.cs:294-295`), the runner branch contract, `ForDelegate`, delegate-basics.md or git-common.md.** The card scopes the change to land children, and those texts already defer to the goal or are unreachable for them.

## Slices

One slice, S1, done red-first in two commits.

- **S1-red (commit 1):** tests only, plus a compiling stub, so the build compiles and the tests fail on their assertions.
  - Add `internal const string LandResolverGitOverrideLine = "";` to `DelegationReportFormatter.cs`. It is not emitted yet.
  - Add `public bool UnpublishedLandChild { get; set; }` to `RemotePreparation`. It is not set or read yet.
- **S1-green (commit 2):** give the constant its text (D-2) and emit it at `:297`. Set `remote.UnpublishedLandChild = true` at `:4130`. Replace the `StartsWith` test at `:1202-1203` with `status == AgentTaskStatus.Failed && remote.UnpublishedLandChild`.

Files:

- `server/Application/Services/DelegationReportFormatter.cs`
- `server/Application/Services/AgentTaskReplyService.cs`
- `tests/Antiphon.Tests/Application/DelegationUnitTests.cs` (class `DelegationReportFormatterTests`)
- `tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.C2583UnpublishedLandChild.cs` (partial `AgentTaskReplyIntegrationTests`; add the V-3 method here, beside its helpers)
- `tests/derived-impact-index.json`: regenerate only if the index tool reports a change (`scripts/antiphon build-slot --label idx -- scripts/antiphon regenerate-derived-impact-index`).

### Existing tests affected

- None break. `C2583_land_resolver_brief_has_one_publication_contract` and `C2583_hand_made_merge_worktree_brief_keeps_the_do_not_commit_line` assert by constant, and the new line adds no `DoNotCommitLine` or `SharedWriteCommitLine` text.
- The C2583 integration methods still see the server verdict set the flag.
- No migration, public DTO, route, operation label, remote script function or statement budget is touched, so the CARD-1782 impacted-classes table does not apply.

## Verification design

Folded here because the brief asks for a witness-first closed table.

### Proves it works now (red at S1-red, green at S1-green)

- **V-1 `C2619_land_resolver_brief_carries_the_git_override_line(bool runnerBound)`**, 2 cases, in `DelegationReportFormatterTests`.
  - Fixture: the C2583 land-child row from `C2583_land_resolver_brief_has_one_publication_contract`.
  - Asserts `IsLandResolverChild` is true.
  - Asserts the brief contains `LandResolverGitOverrideLine` and that the constant is non-empty and names `git-common`, `--force-with-lease` and `never force-push the target`.
  - Red: the stub is empty and not emitted, so the content asserts fail.
- **V-2 `C2619_non_land_briefs_never_carry_the_git_override_line(AgentTaskRole role, WorkspaceMode workspace, bool landShapeMissingStartRef)`**, 4 cases, in `DelegationReportFormatterTests`.
  - Case 1: hand-made Merge Worktree, no start ref.
  - Case 2: Shared Merge.
  - Case 3: Code Worktree.
  - Case 4: Plan Worktree, runner-bound.
  - Each case asserts `IsLandResolverChild` is false, the brief does not contain `LandResolverGitOverrideLine`, and the constant is non-empty. The last assert stops a vacuous pass on the empty stub, so V-2 is red at S1-red.
- **V-3 `C2619_land_child_failed_report_starting_with_the_unpublished_code_keeps_its_own_detail`** in partial `AgentTaskReplyIntegrationTests`, `[Timeout(35_000)]`.
  - Arrange: seed a land child with `SeedLandChildOwnerAsync` and `SeedLandChildAsync`. Settle it with the report `"merge_helper_unpublished: copied prefix\n\nreal failure text\n\n[antiphon-report:<short> failed]"`, which carries its own verdict, so `ApplyClosingVerdict` leaves it alone.
  - Assert: the task is Failed with FailureReason equal to that first line, and the single Failed event's `Detail` is not equal to FailureReason (it is the `DescribeReported` detail).
  - Red today: the prefix flag sets Detail to FailureReason.

### Guards the regression (green at both commits)

- **R-1** `C2583_*` in `DelegationReportFormatterTests`, 3 cases: land brief keeps its one publication contract, and the hand-made Merge keeps `DoNotCommitLine`.
- **R-2** `a_never_commit_*`, 5 cases: no other `CommitOnSettle=Never` brief changes.
- **R-3** `C2583_*` and `C2448_*` in `AgentTaskReplyIntegrationTests`, 3 + 4 methods: the server's own unpublished verdict still sets the event detail and the caller warning (V-2/V-3 of CARD-2583), and the land-child settlement paths are unchanged.

### Positive controls (Mutation)

| PC | Mutation | Expected red |
|---|---|---|
| PC-1 | Delete the `:297` emit of `LandResolverGitOverrideLine` | V-1, both cases |
| PC-2 | Emit the override for every `CommitOnSettle=Never` brief (move it into the `:299` arm too) | V-2 case 1 |
| PC-3 | Restore the `StartsWith` prefix test at `:1202` | V-3 |
| PC-4 | Never set `remote.UnpublishedLandChild` at `:4130` | `C2583_rebase_land_child_with_a_staged_resolution_settles_failed` (caller note lacks the code) |

All four PCs are method-scoped. PC-3 and PC-4 share a file, so they do not batch.

### Inspection

- The D-2 text names each conflicting rule and keeps "never force-push the target".
- No bundle, fragment or `ForDelegate` diff.
- `git merge-tree --write-tree origin/master HEAD` is clean.
- `scripts/antiphon evidence-diff --base 80fb1a7ea50725e9aff11c440528bcd7b5274c21` is clean.

### Checkpoints

- Lane: server2 (Linux, the global runner default from `GET /api/runner-defaults`). No `--runner`, no `--platform`.
- One isolated `Antiphon.Tests` build at the S1-green commit, reused by both rows.
- Roster checked on 2026-12-20:
  - `DelegationReportFormatterTests` has no `C2619*`; `C2583_*` = 3 cases; `a_never_commit_*` = 5 cases. Only `DelegationUnitTests.cs:233` declares that class.
  - `AgentTaskReplyIntegrationTests` has `C2583_*` = 3 and `C2448_*` = 4. No suffix collisions with `C2619_`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-green | `tests/Antiphon.Tests -> bin-c2619-tests/` | brief | `/*/*/DelegationReportFormatterTests/(C2619_*)\|(C2583_*)\|(a_never_commit_*)` | V-1, V-2, R-1, R-2 | all listed, 0 failed | 14 | 15 | false |
| CP-2 | S1-green | CP-1 | settlement | `/*/*/AgentTaskReplyIntegrationTests/(C2619_*)\|(C2583_*)\|(C2448_*)` | V-3, R-3 | all listed, 0 failed | 8 | 3 | false |

- CP-1 Min 14 = V-1 (2) + V-2 (4) + R-1 (3) + R-2 (5). CP-2 Min 8 = V-3 (1) + R-3 (3 + 4).
- Red run at the S1-red commit, its own run with a fresh build and the same filters:
  - CP-1-red: executed 14, failed 6 (V-1 x2, V-2 x4), passed 8.
  - CP-2-red: executed 8, failed 1 (V-3), passed 7.
  - Zero executed, or a build error, is not red.
- `import --plan` (2026-12-20, this commit) imports 2 rows clean: minExecuted 14/8, row timeouts 45/15 min, manifest total 90 min; no `totalTimeoutOverrideReason`.

## Performance budget

Applies [docs/testing-and-build.md#performance-standards](../../testing-and-build.md#performance-standards) and [docs/test-performance-standards.md](../../test-performance-standards.md).

- **Selection.** Two rows on one `Antiphon.Tests` build: 14 unit cases and 8 integration methods. No category batch and no downstream project.
- **Durations.** Measured on server2 on 2026-12-19 for CARD-2583, same test classes and fixtures (plan `2026-12-19-card-2583-plan.md`, Measurements):
  - Cold build: 13 min 09 s.
  - CP-1-shaped brief filter: 19 s wall, 32 ms per case.
  - C2448/C2583 land-child methods: warm p95 about 1.8 s; first-in-host p95 about 16.6 s.
  - CP-2-shaped row: 35-80 s wall.
  - V-3 adds one method of the same shape (about 30 `git` starts, all in shared fixtures). No row approaches 30 min.
- **Phases.**
  - Postgres comes from the assembly's shared `TestDbFixture`, once per run.
  - Each test isolates on a fresh `ScratchGitRepo` and fresh rows.
  - The partial class is already `[NotInParallel]` and `[ParallelLimiter<ProcessSpawnLimit>]`.
  - V-1 and V-2 are pure string building: zero processes, no host.
- **Timeouts.** V-3 uses `[Timeout(35_000)]`, about 2x the first-in-host p95 of 16.6 s, the same as its C2583 siblings. V-1 and V-2 use the class default. Row timeouts are derived by the checkpoint tool, with no override.
- **Clock.** No product deadline is exercised, and the tests use no sleeps.
- **Recording.** TRX and receipts stay in the run's ignored evidence folder. The TRX gives membership per method.

## Risks (blocker class)

- **Authorization (main):** the override must not leak to other roles. Without it, a Code or Merge helper could create branches or force-push. Mitigations:
  - Scope is the existing `IsLandResolverChild` predicate.
  - V-2 pins the non-land shapes, including the hand-made Merge Worktree row and the Shared merge-back seat.
  - D-2 keeps "never force-push the target", and the goal's lease value bounds the owner-branch force-push.
- **Data integrity:** low.
  - The server-side containment gate (CARD-2448) still decides publication, and CARD-2583 still fails an unpublished done.
  - D-4 only changes which failures get the server's detail and warning text. It changes no status.
- **Availability:** none new. The brief grows by about 600 characters, far under the inline brief ceiling.
- **Secrets:** none.
- **Deployment:** until CARD-2583 and this card reach the production rc, server2 land children keep the old brief (D-3).

## Session waiting for input

Not applicable. The plan adds or changes no waiting session.

## Stage split

Single slice. TestDesign is folded into the Verification design above, so the next stage is Code.
