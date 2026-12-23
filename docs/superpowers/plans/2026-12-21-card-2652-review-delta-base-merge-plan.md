# CARD-2652 · Keep merged base commits out of review deltas

GitHub #347 · Plan · 2026-12-21 · Inspected `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

Round two must review the author's changes even if both rounds recorded the same base tip.
Use the existing per-file interdiff for a base merge. Tell the reviewer how many base commits
were excluded and warn on the delta node whenever an incremental file list may be incomplete.
The incident's 300-file delta, 17-file PR and 407-file raw range are three different quantities.
The interdiff can legitimately contain fewer than 17 files.

## Ground truth

Paths below are relative to `server/Application/Review/` unless qualified.

| What the card assumes | What the code does at the inspected commit |
|---|---|
| The previous head is the last one actually reviewed. | `Execution/ReviewWalk.cs:892–916` selects the latest earlier iteration with a head and a completed top-level Publish or NeedsHumanApproval, including FailedContinued. An intake alone does not qualify (CARD-2523). |
| The fork point can move under a fixed tip. | `ReviewIntake.cs:82–149` records tip SHAs. `Execution/ReviewWalk.cs:1058–1113` tests only the recorded tips before taking #163. An unchanged tip and new head lead straight to `ListChangedFilesAsync(S...H)`, including changes merged since S. |
| Delta can intersect with intake's file list. | Intake's snapshot has files, but its stored output has size, owner and pin data. Its summary is bounded. `ReviewWalk.WholeFilesAsync` sets `SinceSha = BaseSha`, which selects GitHub compare again. A live PR's paged list requires the actual `WholeRange` with null `SinceSha` and an unpinned PR target. |
| The host can detect truncation and count base commits. | `server/Infrastructure/Review/GitHubCodeHost.cs:302–336,415–442,575–611` drops completeness on the list API. `CompareAsync` exposes merge base and behind count, and returns `FilesComplete=false` for missing files or ≥300. Commit enumeration is capped at 250. `server/Infrastructure/Git/LocalGitCodeHost.cs:54–107` implements the same comparisons and has complete file lists. |
| Fix-verify is a candidate for reuse. | `ReviewAuthorChange.ComputeAsync` subtracts a first-parent chain from a bounded listing and can fall back to a range. Side branches need not be base commits. Its merge handling can discard an author's edit in a shared file. Keep #115 independent. |
| Narrowing the file list protects packs. | `ReviewWalk.DiffAsync(DeltaScope)` filters sections only for interdiff. `ReviewSelectionSteps.BuildPacksAsync` uses that overload. Both forms of `ReviewStateTemplate`'s `diff.since_last_review` can read a raw incremental range. `ReviewIntakeSteps.DeltaAsync` emits counts and scope metadata. `ReviewWorkflowExecutor.cs:570,659–662` clears warnings per step, persists them and appends them to the summary. |

## Decisions

**D-1. Use reachability at one pinned base.** Let `P,S` be the recorded base and head of
the last reviewed iteration, and `B,H` the current `WholeRange`. Use B for a missing P.
Keep today's first review, skipped intake, same-head steer and changed-tip precedence.
Only a distinct reviewed head needs the following reads, once per cached scope, with the
same binding, immutable SHAs and cancellation token.

1. Use `CompareAsync(S,H)` in place of the incremental list call. Its merge base being S
   proves descent. A rewrite goes through #163 even when P equals B.
2. Use `CompareAsync(B,H)` for the current merge base, behind count and PR paths. Reuse the
   result if S equals B. For a descendant, obtain the old merge base and behind count
   with `GetBranchStateAsync(B,S)`. When S equals B the old values are B and zero.
3. For a descendant, **N = behind(B,S) − behind(B,H)**. The base commits H lacks are
   a subset of those S lacked. The difference counts exactly the newly reachable base
   commits, including a partial merge. For example, going from 5 behind to 2 behind
   excludes 3. Using P for the first count breaks this when the base also advanced.
   Exclude the PR merge commit and the author's subsequent commit from N. Never infer
   N from file counts, a capped commit array or the incident's reported 248.

**D-2. Keep one scope decision in `ReviewWalk`.** A changed tip still selects #163
even if the merge bases match. Compare SHAs
case-insensitively. Keep the old previous-diff request `CodeHostRange(P,S,P)` so it
cannot read the live PR. Pass the already resolved current files to `InterdiffScopeAsync`
and the full fallback. Reuse the walk's range-diff cache and `MoveTo` invalidation.

| Evidence | Scope and explanation |
|---|---|
| P differs from B, the merge base moved, N is positive, or S is no longer an ancestor | Respect the repo's `BaseMovedScope`. Default to #163, matching patch IDs between `P...S` and `B...H` over current PR files. Keep `WholeRange`, `DeltaInterdiff(P,S,unchanged)`, incremental outcome and relative coverage even at zero files. Policy `full` skips the old diff. An unavailable old diff or unrenderable pair keeps the existing explained whole-change fallback. |
| An incremental comparison has incomplete files, with no merge or rewrite | Review the whole PR, including paths beyond the cut. Discard the partial list before applying any path filter. When a merge and cut coincide, use the preceding route and retain the warning. |
| Complete, ordinary descendant with stable base and fork point | Keep the original incremental range, stats, order, `changes since` description and legacy finding recheck. Apply D-3. |
| Prior head is unreachable, or ancestry is unavailable | On NotFound or InvalidRequest for S, Unsupported or missing merge-base evidence, preserve the changed-tip #163 attempt when applicable. Otherwise use the whole PR with the reason. Propagate cancellation, rate limits and service failures. Never label a rewrite or unknown count as a measured merge. |

When N is positive, add a sentence to the scope note, for example “The head merged the
base since abc1234. Left out 3 base commits.” Give the actual review mode and file count.
On a stable tip name the merge without saying the tip moved. Keep #163's existing
changed-tip description and exact non-merge fallback notes. A tip change alone does
not prove a merge. This reuses the current summary and pack prefix without a new DTO.

**D-3. Apply PR membership once.** Use complete `B...H` files as the intake-equivalent
set. If that comparison is incomplete, warn and use the paged whole-PR list once for
a live PR. A complete ordinary increment can still be intersected against those pages.
Keep eval pins. When a pinned or PR-less target has no complete current list, surface
the existing `TooLarge` host failure with a clear reason instead of reading a different
head or certifying a partial list. This applies to the new comparison path only.

For ordinary increments intersect by ordinal `CodeHostChangedFile.Path`. Preserve
rename metadata and PR deletions (keyed by the deleted path per `ReviewDiffAnchors.Sections`).
A deletion imported from the base gets no blanket exemption. Count discarded paths and
warn without listing foreign names in a pack. An interdiff already starts from PR files.
Path intersection alone misses base hunks in a file both sides touched, hence D-1.

Keep the filtered list and rendered diff together. Carry the removed count on the
scope and reuse the existing section filter in `DiffAsync(DeltaScope)` when it is
positive, leaving the raw range cache intact. A zero-file intersection yields empty text.
Route both plain and option-bearing `diff.since_last_review` range fallbacks through that
overload for relative scopes. Preserve the explicit rewrite patch-ID branch, full-range
pinning and caller-requested arbitrary diffs. No checks in individual pack builders.

**D-4. Warn at delta execution.** Carry the diagnostic on the cached scope (an internal
init property suffices). In `DeltaAsync` append it to `walk.Warnings` once, including
when another caller computed scope first. A warning should identify the comparison,
the returned count, possible truncation or missing list, and the chosen recovery. Keep
the merge count in the note and avoid repeating the warning in the note. Trust
`FilesComplete` instead of duplicating GitHub's limit in Application. A complete local
300-file comparison remains valid. Do not retry the same comparison or page its commits.

## Slices

One production change with a test-first commit. Commit and push each before its row.

1. **S1-red** adds `tests/Antiphon.Server.Review.Tests/Review/ReviewMergedBaseDeltaTests.cs`
   and corrects the fixtures listed below. Run CP-1 against unchanged production code.
2. **S1-green** changes `server/Application/Review/Execution/ReviewWalk.cs` (D-1 to D-4),
   `ReviewIntakeSteps.cs` (warning), and `ReviewStateTemplate.cs` (scoped diff). Update
   the `BaseMovedScope` paragraph in [getting started](../../features/012-review-engine/getting-started.md)
   with the stable-tip and truncation cases. Run CP-2. No change to `ICodeHost`, either
   adapter, settings, database, workflow edges or fix-verify.

### Existing tests affected

- In `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`, the linked `ScriptedCodeHost.CompareAsync`
  currently defaults to base drift files or empty. Preserve explicit failures, `PrComparisons`,
  non-PR comparisons and drift behavior. For a scripted push answer the same pair from
  `Ranges` or `Increments` with S as merge base for linear history. Supply current PR
  files for its base/head pair. Do not manufacture PR membership by unioning increments.
- In `tests/Antiphon.Server.Review.Tests/Review/ReviewDeltaReviewedHeadTests.cs` align
  the current PR base and whole files with the two linear tests for simple approval
  and skipped intake. Their PR currently has only `.editorconfig` while the increments
  name Lease and Clock. In the same folder's `ReviewPackSizeTests.cs` advance the fake
  PR to `nextHead` with `src/Old.cs` in its whole change for `C2579_steer_shares_outline_room`.
  Preserve each test's assertions about which head or pack budget was chosen.
- [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) on these eight paths
  selects layering, test fixture cleanup and lane category, plus 53 derived classes
  at the inspected SHA. No Windows-only row, migration, public DTO/route, operation
  label, remote script function or statement budget changes. Leave unchanged
  `ReviewBaseMovedScopeTests`, `ReviewUnreviewedChangeTests`, `ReviewShippedDeltaDetectionTests`,
  `ReviewVerifyUnitsTests`, `ReviewHostApprovalTests` and API/polling consumers to rc.

## Companion sequencing

Schedule #347 first for scope and pack inputs. CARD-2651 (#348) owns verifier, bypass
and proxy placement in `Execution/ReviewReviewSteps.cs`. CARD-2650 (#349) owns
`ReviewDisputes.cs`, replies and resolution. Sequence those two if they share findings,
sync or placement code. Reserve `ReviewWalk.cs`, `ReviewIntakeSteps.cs`, the template
and the linked `ReviewEndToEndFakes.cs` while this slice is open. Reconcile any shared
fixture or getting-started edits before the next Code task. CARD-2649 (#350) owns the
integrated Local walk, injected finding, dispute and golden eval. Preserve its pre-fix
red evidence against the original base and run its combined green after all three fixes.
This card ends at the pack, so it needs neither a model verdict nor a posting rule.

## Known issues

The live PR endpoints can advance if the author pushes during the walk. Keep existing
supersession handling and the 3,000-file PR endpoint limit. This change does not provide
a new snapshot service or change #163's patch equivalence. Explicit related-file reads
and arbitrary template ranges can still supply context outside the delta. The fixture
uses unrelated paths with no such requests. No owned path is mutated by this logic.
Outside writers to a worktree or checkpoint directory remain unsupported under the
[threat model](../../project-context.md#threat-model-operator-decision-2026-11-29).

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and
[R1–R11](../../test-performance-standards.md). Each row is one server Unit batch,
ten results, one isolated build and one TUnit driver. The test project references
`Antiphon.Server.Review` (linked Review sources over Core and Persistence), Tests.Support.Core,
Review.Splitters.TreeSitter and Messaging.Teams. The server consumes Review. The shared
fake also compiles in Antiphon.Tests. Downstream server/API and integration coverage
stays with rc. No additional project, app host or real CLI contract is needed.

- [CARD-2572's measurements](2026-12-17-card-2572-review-refresh-workers-plan.md#cost)
  on Debian 12, 24 cores, analyzers off, gave paired p95 **315.37 s** excluding
  admission for 55 green Review rows of 1–25 results. Run `20261216-204535-45d6`,
  SHA `c3a5cceaca5f2601ea931affea9bb8008f703768`, load 33.11. Build p95 273.46 s
  (99 builds), driver proxy 28.73 s (15 rows). Expect about 5–6 min per row and
  10–12 min combined. Allow 11 min execution per run, 22 min total across both.
- Aim for 10 min build and 60 s driver at about twice p95. The shared row override
  sets both to 10 min, so report driver overruns separately. Use 11 min total execution
  and 25 min hard wall per single-row invocation, allowing 14 min combined admission
  (build/test slot p95 225/195 s). No new per-test timeout. Exact selection and Windows
  timings are provisional under CARD-2652/CARD-1404. TestDesign should refine from
  retained receipts, then collect red, green and the first three comparable rc samples
  per OS without extra runs. Debug any selection, batch, row or run over 30 min.
- Budget 10 s for driver startup/discovery, ≤0.25 s preparation, ≤1 s body and ≤0.1 s
  disposal per result, and 5 s driver teardown. Reuse immutable workflow data per run.
  Keep walks, handler responses, caches and warnings private per case. Container,
  readiness, DB, seed, migration, snapshot/clone and web-host phases are inapplicable.
  Zero setup, product or teardown child starts per test on either OS, including launchers.
  Existing assembly hooks run once. Use a fixed clock and completed handler tasks,
  with a controlled render token for template preview. The handler answers immediately
  inside the existing host timeout on both platforms. No sleeps or speed assertions.
- The product makes at most two comparisons and one old branch-state read for the
  normal decision, plus existing diff reads as needed and paged recovery only on an
  incomplete current list. Reuse results across all consumers of the scope. No per-file
  host calls for filtering. Local comparisons do run git, so use the in-memory host for
  these tests. Record operation timings and outcomes without bodies. Bound the fake
  to the scripted inputs, reject unexpected requests and pass cancellation through.
- Keep ignored `.antiphon/checkpoints/<run-id>/` report, fresh TRX, phase timings and
  exact membership with SHA, OS, load, slot waits, build and execution separate. Record
  HTTP handler spans and any filesystem, process or other calls. Mark missing timings
  unknown and account for wall-time remainder.

## Verification design

### Inspection

Read at `a736339e55d90bfd50eaba264818270018f94ec8`. The seven C2652 methods are
new. Each V or R method yields one server Unit result. Run the same ten methods in CP-1
and CP-2. Keep the production contracts and fixture changes in S1 above.

| Bodies read | Boundary exercised |
|---|---|
| `ReviewDeltaReviewedHeadTests` and its `World`, `ReviewPackSizeTests.C2579_steer_shares_outline_room` and its `World`, linked `ScriptedCodeHost` list, diff, compare and branch-state methods, `ScriptedPr.Push` | R-1–R-3 distinguish the last reviewed head from intake, and a steer from the next push. |
| `ReviewBaseMovedScopeTests`, `ReviewUnreviewedChangeTests.GH291_a_zero_file_delta_leans_on_the_round_it_is_relative_to`, `ReviewWalk` binding, reviewed iterations, `MoveTo`, scope, interdiff and both diff overloads, `ReviewCoverage.UnreviewedAsync` | V-1–V-3, V-6, V-7 cover selection, relative coverage and fallback. |
| `ReviewHostApprovalTests` GitHub fixture, `GitHubCodeHost` compare, branch state, pagination, commit and diff reads, file and failure parsing, `ReviewIntake.Pin`, `ReviewDryRunCodeHost` | The seven primary cases use the real adapter. V-4 checks the host's completeness flag. Local adapter contract read only. |
| `ReviewIntakeSteps.DeltaAsync`, `ReviewShippedDeltaDetectionTests.World`, `ReviewWorkflowExecutor` warning clear and capture, `ReviewIntake.Summary` | V-4, V-5 check warnings where the executor collects them. The summary lists only 200 paths. |
| `ReviewContextPlanTests` shared prefix case, `ReviewSelectionSteps.BuildPacksAsync`, `Prefix`, `ComposePackAsync`, `ReviewDiffAnchors.Sections` | V-1–V-3, V-6, V-7 inspect both pack bodies. V-5 also tests direct consumers because pack ranking can hide extra sections. |
| `ReviewStateTemplateTests.RenderChangedAsync`, `ReviewVerifyUnitsTests` rewrite case, `ReviewAuthorChange.ComputeAsync`, `ReviewStateTemplate.TryBuildAsync` and `ReviewTemplateDiffOptions.Apply` | V-5 reaches both template branches with a linear history. The separate rewrite renderer is unchanged. |

### Delivery inventory

No new or changed asynchronous delivery, queue, durable handoff, recovery worker
or session input. All reads are awaited in one walk. For the same run, iteration
and head, check the returned delta output, the step's warning list and the actual
text for each group key. The handler substitutes for GitHub transport, dry-run
records status locally and direct composition stops before artifact storage.
These probes make no claim about persisted nodes, reviewer receipt or publication.

### Proves it works now

**Shared fixture.** In `ReviewMergedBaseDeltaTests` use seven plain `[Test]`
methods, no argument expansion. Give each scenario a private handler, client,
`CodeHostResponseCache`, router and services with both policy and `ReviewSettings`
options (status URL). Use `ReviewWorkflowYaml.LoadDefault()`, default fix-verify,
no shipped sources, a fixed clock and `DryRun = true`. Serve one synthetic repo
and PR except in the PR-less case. Return completed GET responses with the
request attached. Reject unexpected traffic. Provide both old and new reads
so a missing stub cannot explain a failure.

1. Use distinct 40-hex SHAs with distinct short prefixes. At P,S require a
   whole first scope with the old files. Record a successful top-level `publish`,
   add the next iteration, advance subject and live responses to B,H and call
   `MoveTo` on that walk. Separate the two rounds' read logs. For each success
   run the real `DeltaAsync` and inspect `ScopeAsync` again. Compare output
   `range`, `description`, `files` and presence/value of `interdiff` against
   the expected values. Check summary totals, mode and note. Use existing
   fields only so the red commit compiles.
2. Key reads by range, representation and page. JSON for S...H, B...H and
   B...S includes `base_commit.sha`, `merge_base_commit.sha`, `ahead_by`,
   `behind_by`, ordered files with statuses and stats, and commit SHAs with
   parents. Serve P...S separately when P differs. Diff requests get real
   unified sections for P...S, raw S...H and the current PR. The live PR files
   endpoint serves the relevant round, in pages of 100. Do not share a refresh
   read cache across rounds. Inspect scope reads before any template calls.
   A second consumer of the cached decision adds no comparisons or paging.
3. Use `app/A.cs` (A), `app/Carry.cs` (C), `api/Endpoint.cs` and
   `api/Controller.cs`. P...S has `AUTHOR_OLD` in A and `CARRIED` in C.
   B...H has `AUTHOR_NEW` in A and the same patch in C with a shifted hunk.
   S...H has the new edit and two foreign sections with distinct `BASE_API`
   markers. Assert these inputs independently. Neither title nor check text
   supplies markers. For each nonempty merge result feed `walk.DiffAsync(scope, ct)`
   into `Prefix` with diff enabled, ample room, no unrelated context, then
   `ComposePackAsync` for two distinct non-shadow groups with their own checks.
   Check both group keys. Each pack must include A's full section with
   `AUTHOR_NEW` in the diff spans and the scope explanation in the prefix.
   Reject foreign paths and markers anywhere in either body. Check the exact
   section keys and included ledger paths as well.
   Require `CARRIED` only on whole-PR fallback or policy. Normalize line endings.

| ID | Method | Primary result on CP-2 | First decisive difference on CP-1 |
|---|---|---|---|
| V-1 | `ReviewMergedBaseDeltaTests.C2652_StableTip` | S forks at M0. Two base commits reach B before round one, P=B. X merges S and B, then H edits A. Merge bases for S...H, B...S and B...H are S, M0 and B. Gaps 2 → 0. Require DeltaInterdiff(B,S,1), whole range B,H, incremental outcome and A alone. Report two excluded base commits without claiming the tip moved. | `stable-link` has no interdiff. Raw A and both API files enter scope. |
| V-2 | `ReviewMergedBaseDeltaTests.C2652_MovedTip` | Same graph with P=M0. P...S has gap zero. Keep #163's moved-base description, DeltaInterdiff(P,S,1) and A alone. Require the two excluded base commits in note, delta and both packs. | `moved-count` finds no measured exclusion even though the file selection succeeds. |
| V-3 | `ReviewMergedBaseDeltaTests.C2652_OverlapOnly` | B has five commits after M0. Merge through the third and edit A. Sole path A in all three diffs. Put BASE_HUNK far from AUTHOR_NEW in raw S...H only. Expect A's current PR section in both packs, gaps 5 → 2, three excluded, interdiff unchanged count zero. | `shared-hunk` sees BASE_HUNK in the composed text. Path intersection cannot remove it. |
| V-4 | `ReviewMergedBaseDeltaTests.C2652_CompareLimit` | Stable linear pushes using the completeness cases below. Resolve scope first, clear walk.Warnings as the executor does, run delta and inspect warnings again after reading cached scope. | `cut-mode` returns incremental for the 300-file comparison with a small PR. |
| V-5 | `ReviewMergedBaseDeltaTests.C2652_PathBackstop` | Stable linear push. Keep exactly the rename and PR deletion below, one removed-path warning, incremental range B,H,S and clean text in all three consumers. | `kept-paths` also contains the restored path. |
| V-6 | `ReviewMergedBaseDeltaTests.C2652_FullPolicy` | V-1 with only the matching repo overriding the default to full. Expect full outcome, B,H without interdiff, A and C, the policy reason and two excluded commits. Supply a readable P...S diff and prove it was never read in round two. | `policy-mode` is incremental. |
| V-7 | `ReviewMergedBaseDeltaTests.C2652_PreviousDiffGone` | V-1 with P...S **diff only** returning 404 in round two. B...S JSON still succeeds. Require the old-diff attempt, full outcome, A and C, no interdiff, the unreachable-head reason with S and two excluded commits. | `gone-mode` is incremental despite the old diff being unavailable. |

**History controls within those methods.** Keep the primary assertion first.
For V-1 also leave A unchanged across the merge. Require zero files, empty scoped
text, incremental outcome and `DeltaInterdiff(B,S,2)`. With only the publish
record and no non-shadow review in round one, `ReviewCoverage.UnreviewedAsync`
must still name iteration 1. No empty pack counts as the primary witness.
In V-2 advance the tip without merging it (H edits A directly on S,
both forked at M0, gaps 2 → 2). Separately rewrite H at the same tip
P=B=M0 (S...H merge base M0, S absent from H's ancestry). Both must use
#163 with A alone, one unchanged file and no measured merge claim. Keep the
old diff readable. For the rewrite, give H and S an identical C patch so
the raw comparison includes C while the interdiff omits it.

**Completeness cases in V-4.** Use separate inputs, stable fork and no merge
except where stated. Check exact paths against the generated inventory. Check
each affected comparison appears once in the step diagnostics with its count,
possible cut or missing list and chosen recovery. Allow a combined warning.
Do not count the warning again in the scope note.

| Increment S...H | Current B...H | Required result |
|---|---|---|
| 299 | Same 299, complete | Original order and stats, incremental, no warning. |
| 300 | Complete A and C. The increment contains A and 299 reversions, no C. | Full A and C, no interdiff. Intersection alone would lose C. Warn for S...H. |
| 300 | First 300 of 301 | Full 301, including the last unique path on page four, with both comparisons diagnosed. Require one page sequence. |
| Only file 301 | First 300 of 301 | Page once and retain file 301 alone as incremental. Warn for B...H. |
| A only | 300 including A on a pinned target, then without a PR number | Expect `CodeHostException` of kind `TooLarge` with reason and no live PR request. Start a fresh current walk with prior history. For the pin, seed serialized `ReviewIntake.IntakeOutput` with `ReviewIntakePin(B,H,otherLiveHead)` before binding. |
| Missing `files` member | Complete A and C | Recover both and warn for a missing list. In the V-1 graph with the same omission, keep the warning and prefer interdiff (A only). |

As the host-independent boundary control, use the linked scripted host with
explicit complete comparisons for a 300-file linear increment and current PR,
matching B...S branch state. Require incremental with no cut warning. This
covers the Local completeness contract without starting git.

**Rendering in V-5.** Give S a new `src/gone.cs` that H removes, so it is absent
from B...H. Use a real PR deletion `src/Gone.cs` and a rename `src/Old.cs` →
`src/Z.cs` with a changed line. Serve the increment in Z, gone, Gone order,
`previous_filename` on Z, status `removed` and `+++ /dev/null` on both deletions.
Use distinct incremental and PR stats. Assert ordered retained records, including
the previous path and incremental stats. Check a count of one removed without
leaking the name. Give all three sections distinct text markers.

- Confirm raw `DiffAsync(scope.Range, ct)` still has `RESTORED_ONLY` before and
  after scoped rendering. Require only Z and Gone with both kept markers from
  `DiffAsync(scope, ct)`. Also check a restored-only increment gives zero files
  and empty scoped text.
- Preview `{{ diff.since_last_review() }}` and
  `{{ diff.since_last_review({"order":"path"}) }}` separately via
  `ReviewStateTemplate.TryBuildAsync` with a cancelable render token. S is H's
  sole parent. Allow the template's own commit and diff reads, verify it avoids
  the patch-ID branch, decode the untrusted JSON string and require both kept
  markers, neither foreign text nor path, and Gone before Z in the ordered form.
  Keep data well below the window so truncation cannot satisfy the exclusions.

**Failure controls in V-7.** On fresh linear pushes keep the A increment,
whole A and C, and both B comparisons valid. Change just S...H JSON. Missing
merge base, 404, 422 or a directly thrown Unsupported host error must yield
an explained full PR without a measured count. With a changed tip and
unavailable ancestry keep the readable #163 comparison. For 429, 503 and
caller cancellation from the handler require RateLimited, Unavailable and
cancellation respectively. A silent fallback would succeed on these inputs.

### Guards the regression

| ID | Existing method, green on both trees | Fixture and decisive assertion |
|---|---|---|
| R-1 | `ReviewDeltaReviewedHeadTests.A_simple_change_round_that_reached_the_approval_check_is_reviewed` | Align BaseSha, BaseTip and MergeBase with FirstBase. Include Lease in the whole PR. Keep the simple-change approval and require the FirstHead increment, its short-SHA description and Lease alone. |
| R-2 | `ReviewDeltaReviewedHeadTests.An_unreviewed_round_between_is_skipped_and_delta_runs_from_the_last_reviewed_head` | Same base alignment. Include Lease and Clock. Keep the middle intake's Clock-only range as a decoy. Require FirstHead as SinceSha and Lease then Clock. |
| R-3 | `ReviewPackSizeTests.C2579_steer_shares_outline_room` | Finish the original same-head steer assertions before advancing the fake. Keep src/A.cs and src/B.cs in the whole change and add Old with its text at nextHead. The steer gets two outlines at the 1,000-token tier. The push gets only Old at 400 tokens, no tier and one headers-only section. |

### Guard inventory

The guards protect review coverage, the accuracy of the exclusion and the text
consumers actually receive. The same-head budget in R-3 is a compatibility
control. No new delivery guard or untested safety guard was identified.

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1 starts at the last reviewed iteration, skipping intake-only heads. | PC-1 |
| G-2 | D-1/2 recognize a merged base even under a fixed tip. | PC-2 |
| G-3 | D-1 measures both gaps against B, including when P differs. | PC-3 |
| G-4 | D-1 excludes only the newly reachable commits on a partial merge. | PC-4 |
| G-5 | D-2 keeps changed-tip precedence without evidence of a merge. | PC-5 |
| G-6 | D-1/2 require descent for the ordinary increment. | PC-6 |
| G-7 | D-2 keeps an empty interdiff relative to its reviewed head. | PC-7 |
| G-8 | D-2/3 supply the current PR patch even for a path shared with the base. | PC-8 |
| G-9 | D-2 discards an incomplete ordinary increment before path filtering. | PC-9 |
| G-10 | D-3 recovers complete live PR membership before using it. | PC-10 |
| G-11 | D-3 refuses partial membership when live recovery is unsafe. | PC-11 |
| G-12 | D-4 reports incompleteness at delta execution even after a cache hit. | PC-12 |
| G-13 | D-3 intersects increment records by ordinal path, including deletions. | PC-13 |
| G-14 | D-3 filters scoped sections without replacing the raw range. | PC-14 |
| G-15 | D-3 uses scoped evidence in the plain template fallback. | PC-15 |
| G-16 | D-3 applies template options to scoped evidence. | PC-16 |
| G-17 | D-2 respects the repo's full policy on a stable-tip merge. | PC-17 |
| G-18 | D-2 falls back to the whole PR if the old diff is gone. | PC-18 |
| G-19 | D-2 treats missing ancestry as unknown. | PC-19 |
| G-20 | D-2 limits recovery to recognized failures and propagates operational errors. | PC-20 |

### Positive controls

**20 guards, 20 mapped, 0 missing, 0 duplicate PC maps.** One compiling variant
per ID, all `higher-tier-required` (`binding-missing`), **binding required after Code**.
Code runs ordinary V/R only. Review judges the design and red/green
evidence before land. At confirmed landing bind [each recipe](../../mechanical-pc-contract.md)
to its unique source edit, preimage, hashes, actual assertion and method command.
All controls target `Execution/ReviewWalk.cs` except PC-12 in
`ReviewIntakeSteps.DeltaAsync` and PC-15/16 in `ReviewStateTemplate.TryBuildAsync`.
Use the indicated labels as assertion messages in new tests. Within each
scenario check the named difference before counts, read logs or summaries
that would also change. In particular, compose both V-3 packs before checking
the hunk exclusion, then check the count and scope metadata.

| PC | Variant, reachability and compiling defect | Detecting filter | Required red, correct → mutant |
|---|---|---|---|
| PC-1 | Intake · In `PreviousReviewedIteration` admit the immediately preceding intake alongside reviewed iterations. Both candidate ranges are scripted. | `/*/*/ReviewDeltaReviewedHeadTests/An_unreviewed_round_between_is_skipped_and_delta_runs_from_the_last_reviewed_head` | Existing scope.Range equality, SinceSha FirstHead → MiddleHead. |
| PC-2 | Tip only · For proven descendants use P differs from B as the entire merge routing predicate. Both the fork movement and the positive gap would independently catch V-1. | `/*/*/ReviewMergedBaseDeltaTests/C2652_StableTip` | `stable-link` (B,S,1) → absent even if membership removes both API files. |
| PC-3 | Old tip · Read the old gap against P instead of B. P...S remains readable and tip movement still selects #163. | `/*/*/ReviewMergedBaseDeltaTests/C2652_MovedTip` | `moved-count` two base commits → no positive count. |
| PC-4 | Residual · Use the old gap as N. Only a partial merge leaves a nonzero current gap. | `/*/*/ReviewMergedBaseDeltaTests/C2652_OverlapOnly` | `partial-count` 3 → 5 base commits. |
| PC-5 | Fork only · Remove changed tip as an independent reason to select #163. The primary merge still qualifies. The next pair has equal forks and gaps. | `/*/*/ReviewMergedBaseDeltaTests/C2652_MovedTip` | `tip-only-link` (P,S,1) → absent. |
| PC-6 | Rewrite · Treat any nonempty S...H merge base as descent. In the rewrite case both heads fork from M0 with no base movement. | `/*/*/ReviewMergedBaseDeltaTests/C2652_MovedTip` | `rewrite-link` (B,S,1) → absent. |
| PC-7 | Empty · Set the returned interdiff metadata to null only when no patch changed. The ordinary merge still has one changed patch. | `/*/*/ReviewMergedBaseDeltaTests/C2652_StableTip` | `empty-mode` incremental → full at zero files. |
| PC-8 | Wrong patch · In the scope overload fetch the range with SinceSha set to the interdiff's previous head when present. Keep path filtering. The base hunk shares A and fits both packs. | `/*/*/ReviewMergedBaseDeltaTests/C2652_OverlapOnly` | `shared-hunk` zero → two packs containing BASE_HUNK. |
| PC-9 | Trust cut · Treat an increment with a nonempty file list as complete. A remains in the small PR, so intersection can still succeed. | `/*/*/ReviewMergedBaseDeltaTests/C2652_CompareLimit` | `cut-mode` full → incremental. |
| PC-10 | Partial PR · Use the partial B...H files directly on the live recovery branch. The first two inputs have complete current lists. | `/*/*/ReviewMergedBaseDeltaTests/C2652_CompareLimit` | `paged-pr` 301 → 300 files. |
| PC-11 | Partial pin · In the refusal branch return the partial current files. Give the pinned case a complete A increment matching its first entry. | `/*/*/ReviewMergedBaseDeltaTests/C2652_CompareLimit` | `pin-refusal` TooLarge → successful scope. |
| PC-12 | Lost warning · Skip copying the scope diagnostic to the step. Scope was warmed and step warnings cleared. Recovery still returns A and C. | `/*/*/ReviewMergedBaseDeltaTests/C2652_CompareLimit` | `cut-warning` one S...H diagnostic → zero. |
| PC-13 | Case fold · Change only the PR membership comparer to OrdinalIgnoreCase. The deleted paths differ only by case. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PathBackstop` | `kept-paths` Z, Gone → Z, gone, Gone. |
| PC-14 | Raw sections · Restore the interdiff-only filter in the scope overload. The ordinary range is primed with the removed section. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PathBackstop` | `scoped-text` RESTORED_ONLY absent → present. |
| PC-15 | Plain range · In the exact no-argument reader pass the raw incremental range to the window. The direct scope check still passes. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PathBackstop` | `plain-text` RESTORED_ONLY absent → present. |
| PC-16 | Options range · In the bound call narrow only interdiffs. Path ordering retains every supplied section and the plain reader is intact. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PathBackstop` | `ordered-text` RESTORED_ONLY absent → present. |
| PC-17 | Global policy · Use the instance default in the merge branch. The previous patch is available and the matching repo alone requests full. | `/*/*/ReviewMergedBaseDeltaTests/C2652_FullPolicy` | `policy-mode` full → incremental. |
| PC-18 | Unreadable · On a failed old-diff comparison return the S...H increment. Its JSON succeeds independently of the P...S diff 404. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PreviousDiffGone` | `gone-mode` full → incremental. |
| PC-19 | Assumed descent · Substitute S for the missing S...H merge base before deciding. Keep both B comparisons linear and complete. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PreviousDiffGone` | `unknown-mode` full → incremental. |
| PC-20 | Broad catch · Include RateLimited in the recoverable S...H error filter. A healthy current list masks the outage. | `/*/*/ReviewMergedBaseDeltaTests/C2652_PreviousDiffGone` | `rate-limit` RateLimited → successful scope. |

Post-land SourceLanding Mutation runs **all 20** separately using the
[method-scoped protocol](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451)
and the checkpoint driver for `tests/Antiphon.Server.Review.Tests`. For each row,
build and prove baseline green, apply its single defect and rebuild for the named
red, restore original bytes even on failure, force a rebuild and prove green.
Each phase executes one method, skips zero, exits 0/1/0 and fails 0/1/0.
Keep separate fresh phase outputs, TRX, command and build identities, failure
sites and restoration evidence in the assigned external evidence root. A build
error, missing case, stale binary, setup failure or different red earns no credit.

### Out of scope

- Live GitHub, git processes, full workflow storage, polling and model calls
  would not strengthen the file, warning or text assertions. Leave #115,
  arbitrary template ranges, request pinning outside this decision and existing
  diff-source recovery to their own tests. A new check for outside writers on
  owned paths would be redundant complexity.
- [CARD-2651](2026-12-21-card-2651-out-of-diff-verifier-plan.md) owns
  `C2651_Merged_endpoint` in the API partial. Supply its own graph, whole
  B...H2 files and diff, old diff and explicit comparison overrides. Its
  injected F6/F9 candidates must reach placement even with clean packs.
  [CARD-2650](2026-12-21-card-2650-out-of-scope-disputes-plan.md) owns
  `ReviewOutOfScopeDisputeTests`. Its pinned `Heads` and `PrComparisons`
  describe the reviewed whole PR independently of incremental membership.
- Keep the sequencing above. Preserve CARD-2649's pre-fix Local baseline
  before the component fixes, then check the integrated walk and golden case
  after all three. Keep a legacy posted finding available for the dispute
  even when the new placement rule prevents a thread. Coordinate shared
  guide edits at each landing. No companion method belongs in these filters.

### Existing tests affected

R-1–R-3 are the only existing tests to edit. In the linked fake preserve
`PrComparisonFailure`, explicit `PrComparisons`, non-PR ref/source answers,
base-drift behavior and pinned `Heads`. For a linear push match the exact
`Ranges` pair before `Increments` and report the earlier head as merge base.
Use the independently supplied whole data for the PR's base/head pair.
`Push` changes the head and increment only. Set `Files` and `Diff` explicitly
for R-3. The fake's branch state is one PR-wide value, so use the handler for
historical gaps. Do not infer them from `Push` or the commit list.

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782)
on the eight S1 paths returned `C1729LayeringGuardTests`,
`TestFixtureCleanupGuardTests`, `TestLaneCategoryGuardTests` and 53 derived
classes, no Windows row. The broad `ReviewWalk` and linked fake entries also
report owed consumers. Keep the neighboring classes named under Slices and
`ReviewContextPlanTests`, `ReviewStateTemplateTests`, `ReviewEndToEndApiTests`,
`ReviewConversationReplySyncTests` and `ReviewPollingApiTests` with rc.
No migration, public DTO/route, operation label, remote script function or
statement budget is affected.

### Cost

- **Timing basis.** No local checkpoint history for these methods.
  [CARD-2579's extended sample](2026-12-17-card-2579-plan.md#cost) includes
  69 green Review rows of 1–25 results through `20261218-025212-227a`
  (Debian 12, 24 cores, load 4.27–61.81, analyzers off). Nearest-rank p95
  excluding admission was 288.47 s build, 25.43 s driver and 312.48 s paired
  (`20261216-121811-a3a3`, `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`,
  load 39.52). Use this larger sample to refine the preliminary budget.
  These are project proxies. Exact filters and Windows remain provisional
  under CARD-2652/1404. Capture both commits and the first three comparable
  rc samples per OS without extra runs.
- **Code floor 22 min** = 2 × 11. Expect about 6 min per tree (5.5 min
  build plus 30 s driver including setup), 12 min total before queues.
  Twice paired p95 is 10.42 min, rounded up to 11. Keep a 10 min shared
  build/row override and a separate 51 s driver target because the tool
  couples those deadlines. Admission p95 is 120/165 s for build/test.
  Allow 240/330 s respectively within a 21 min hard wall per invocation.
  No new per-test timeout. The importer writes 33 min per row and a 90 min
  manifest default. The runner derives `max(30, 2 × sum + 10)`, or 54 min
  for both rows and 32 min per selected After. The command below supplies a
  `totalTimeoutOverrideReason` for the single-row 11 min execution cap.
- **Mutation floor 360 min** = 20 × (6 baseline + 6 mutant + 6 restored).
  The same sample's 11 one-result pairs had median 161.68 s, maximum
  315.37 s. Allow 6 min per forced build and exact detecting filter including
  setup. Baselines cost 120 min and red/restore-green cycles 240 min.
  **Combined execution floors 382 min.** Allow a further 10 min for inventory
  and reporting (392 min total excluding authoring, binding, queues and
  reruns). Each PC is independent, never one long batch. Refer any selection,
  row, batch or run expected or observed over 30 min to Debug with evidence.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams), 1–6.**
  For each V and R, setup/product/teardown start **0/0/0** children including
  helpers on Linux and Windows (0 s Windows launch penalty). One driver,
  discovery and assembly hooks per row. No CLI contract or external service.
  Construct two iterations directly, with a third only for R-2. Use one
  shared path for overlap, two groups to expose a bad pack, tiny hunks and
  generated metadata up to the first file beyond the cut. Keep R-3's sizes
  for tier selection. Fake time, controlled render cancellation and immediate
  handler completion inside the host deadline replace sleeps and speed checks.
- **7–12.** Share immutable inputs. Keep walks, caches, logs, providers and
  responses private so independent methods can overlap without a process
  limiter. Reuse the scope, current files and raw range cache. Index paths and
  sections once per input. Scanning the whole PR for every increment path
  would quadruple work on doubled input. Two cold builds are necessary across
  different SHAs. Grouping all three classes per tree saves four builds over
  one per class per tree, about 10.5 min at median 157.94 s. Each selection
  covers only the seven witnesses and the three edited controls. No missing
  seam or blocking budget gap.
- Follow the phase budgets and retention rules above. Budget 10 s discovery,
  at most 0.25/1/0.1 s setup/body/cleanup per result, 5 s driver teardown
  and 1.5 s remaining overhead within 30 s. Retain per-test phase data
  (`ANTIPHON_TEST_PHASE_ROOT` where available), per-call timings, unknowns
  and remainder separately from waits and wall time. No DB, Docker, web host,
  readiness, migration, seed or clone phases.

### Checkpoints

Portable Any lane, server Unit, unpinned. Use the assigned worktree and the
committed SHA of each pushed slice. Run the command once with `S1-red` and
once with `S1-green` at their respective commits. The checkpoint tool owns
the build slots. These are the only ordinary builds and tests.

```sh
after=S1-red
sha=$(git rev-parse HEAD)
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-21-card-2652-review-delta-base-merge-plan.md \
  --after "$after" --expected-source-sha "$sha" --row-timeout 10m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2652 single row at twice 312.48s paired p95" \
  --hard-wall-timeout 21m
```

On exit 75 use `scripts/antiphon checkpoints wait --run <run-id> --expected-source-sha "$sha"`
until terminal. Exit 4 leaves the row unrun. Retain unedited CHECKPOINT lines,
source/build proof and fresh `.antiphon/checkpoints/<run-id>/rows/<id>/run.trx`
per row. Min is the `--min-executed` floor. Compare expanded names as well.
The existing prefixes each match once. Require all seven new names and all
three controls once, no extras or skips. Only the seven indicated assertion
failures prove red. Repair any fixture, build or discovery error on the red
tree before the fix.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.Review.Tests -> bin-c2652-red/` | delta-red | `/*/Antiphon.Tests.Review/(ReviewMergedBaseDeltaTests*)\|(ReviewDeltaReviewedHeadTests*)\|(ReviewPackSizeTests*)/(C2652_*)\|(A_simple_change_round_that_reached*)\|(An_unreviewed_round_between*)\|(C2579_steer_shares_outline_room*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, R-1, R-2, R-3 | 10 executed, 7 new assertion failures, 3 pass, 0 skipped | 10 | 11 |
| CP-2 | S1-green | `tests/Antiphon.Server.Review.Tests -> bin-c2652-green/` | delta-green | `/*/Antiphon.Tests.Review/(ReviewMergedBaseDeltaTests*)\|(ReviewDeltaReviewedHeadTests*)\|(ReviewPackSizeTests*)/(C2652_*)\|(A_simple_change_round_that_reached*)\|(An_unreviewed_round_between*)\|(C2579_steer_shares_outline_room*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, R-1, R-2, R-3 | 10 passed, 0 failed or skipped | 10 | 11 |
