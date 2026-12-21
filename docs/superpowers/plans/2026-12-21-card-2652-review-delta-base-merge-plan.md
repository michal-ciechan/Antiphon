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

## Test scope for TestDesign

Use the real `GitHubCodeHost` with an in-memory HTTP handler as in `ReviewHostApprovalTests`
to exercise the actual 300 boundary. Use a dry-run `ReviewWalk` for status writes.
Provide both the pre-fix and fixed reads, including JSON and unified-diff representations.
Script the parents on the compare response so the template's commit reader sees the
same ancestry. For V-5 use template preview with default options and with `{"order":"path"}`.
Build a real first scope at S, record a successful top-level publish and advance to H.
For the merge cases run `DeltaAsync`, inspect the cached scope and scoped sections, and
compose two actual groups with `Prefix` and `ComposePackAsync` as in `ReviewContextPlanTests`.
Require the author's marker in both packs and assert absence of the foreign paths and
marker text in every pack. Do not accept empty packs or only a file count.

| ID | New single-result method in `ReviewMergedBaseDeltaTests` | Expected witness and pre-fix failure |
|---|---|---|
| V-1 | `C2652_StableTip` | Fork S from M0 with changes to `app/A.cs` and one carried file. Two base commits add `api/Endpoint.cs` and edit `api/Controller.cs` before round one records B. Merge X with parents S and B, then H changes A. Only A's updated PR patch survives, with interdiff and 2 base commits excluded. Today the two API paths leak. |
| V-2 | `C2652_MovedTip` | Same graph with P=M0 in round one. Keep #163 and its unchanged-file count, omit both API files and report the merge and 2 excluded commits. Today the merge count is absent. |
| V-3 | `C2652_OverlapOnly` | A partial merge reduces the gap from 5 to 2. Only a shared PR path changed, with a base-only hunk in the raw range. Require 3 excluded commits and only the author's PR hunk. Today the base hunk survives. |
| V-4 | `C2652_CompareLimit` | With a linear push, test 299 complete, then 300 with an independently complete small PR, then 300 with a 301-file paged PR. Precompute scope and clear step warnings before delta. Require incremental at 299. At 300 require a warning in `walk.Warnings` and a full review, including file 301 when present. Today the cut is silent. |
| V-5 | `C2652_PathBackstop` | Stable ancestry with a file restored to base, a rename and a PR deletion. Keep rename and deletion, omit restored path, warn with the count, and exercise both template forms and scoped diff. Today the extra file and text survive. |
| V-6 | `C2652_FullPolicy` | Same-tip merge with repo policy full. Include a carried PR file, no API files or old diff read, report merge count. Today this is incremental. |
| V-7 | `C2652_PreviousDiffGone` | Same-tip merge with an unreadable previous PR diff. Require full PR, reason and count. Today it admits the raw range. |

### Checkpoints

**Any lane, server Unit.** `GET /api/runner-defaults` and `GET /api/session-runners`
showed an eligible default and available Linux and Windows lanes. Leave placement
unpinned. TestDesign owns final verification
and should retain one table. The three existing method prefixes each match once in
the two existing classes. The new class and `C2652_` prefix were unused. Require
the exact seven new and three existing results in each fresh TRX. No extra suite.
The plan importer accepted both rows. The overrides below replace its 33-minute
derived row allowance and 90-minute manifest total for these single-row runs.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.Review.Tests -> bin-c2652-red/` | delta-red | `/*/Antiphon.Tests.Review/(ReviewMergedBaseDeltaTests*)\|(ReviewDeltaReviewedHeadTests*)\|(ReviewPackSizeTests*)/(C2652_*)\|(A_simple_change_round_that_reached*)\|(An_unreviewed_round_between*)\|(C2579_steer_shares_outline_room*)` | V-1–V-7, existing controls | 10 executed, 7 new assertion failures, 3 pass, 0 skipped | 10 | 11 |
| CP-2 | S1-green | `tests/Antiphon.Server.Review.Tests -> bin-c2652-green/` | delta-green | `/*/Antiphon.Tests.Review/(ReviewMergedBaseDeltaTests*)\|(ReviewDeltaReviewedHeadTests*)\|(ReviewPackSizeTests*)/(C2652_*)\|(A_simple_change_round_that_reached*)\|(An_unreviewed_round_between*)\|(C2579_steer_shares_outline_room*)` | V-1–V-7, existing controls | 10 passed, 0 failed or skipped | 10 | 11 |

Run once per committed slice in the assigned worktree. Substitute `S1-green` for
`S1-red` only at the fix commit. The checkpoint tool leases the slots.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-21-card-2652-review-delta-base-merge-plan.md \
  --after S1-red --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 10m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2652 single row at twice 315.37s paired p95" \
  --hard-wall-timeout 25m
```

On exit 75 use `scripts/antiphon checkpoints wait <run-id>` until terminal. Keep the
unaltered CHECKPOINT lines, source/build proof and counts for both commits. Build,
fixture or discovery errors do not prove red. Exit 4 leaves the row unrun.
