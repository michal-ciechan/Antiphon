# CARD-2651 — Keep unrelated findings out of PR threads

GitHub #348 · 2026-12-21 · Antiphon board, revision 1 · source `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`

The security Major F6 and ordinary Major F9 should appear as advice in the review summary, with no comments on the unrelated test file and no request for fixes. A stale-documentation finding with adequate facts and worth **0.50** should still get a proxy under `any-file`. This must work even when a reviewer reads files beyond its pack.

## Ground truth

Paths below are relative to `server/Application/Review/` unless qualified.

| Card assumption | What the code does at this base | Design consequence |
|---|---|---|
| A merge contaminated the reviewer delta, so placement needs a PR membership test. | `Execution/ReviewReviewSteps.cs` (`CollateAsync`, 945, 1106–1127) already reads `walk.DiffAsync(walk.WholeRange, ct)`. `ReviewDiffAnchors.Locate` accepts right-side additions and context, then a head-file match yields `InDiff=false`. A missing anchor is dropped. | Use the surviving candidate's line-level `InDiff`, including an unchanged line in a changed file. The delta, pack membership, a path list and the eventual proxy host all answer different questions. |
| Bypass skips verification. | `VerifyCoreAsync` asks both questions except for deterministic conventions/regex. `VerifyOutcome` (2289) short-circuits after the null-facts case. Verify checks candidate flags only. Publish also unions primary and folded check flags, including `SEED-0002`'s security flag. | Enforce scope before the bypass return at both callers. A test with only a check-level flag can already drop on low facts today. Exercise the explicit finding flag too. |
| The verifier declares a finding unrelated or uncovered. | `ReviewVerification` has nullable facts, worth and two reasons. The prompt (1597–1600) includes materiality and design intent in worth. There is no typed relevance or missing-context bit. Facts below the effective floor drop, equality passes. Major advice is opt-in under #267. | Use scores, never parse prose. Separate low worth from insufficient evidence and protect the inclusive worth boundary. |
| A summary finding stays off threads and cannot block. | `PublishAsync` (1928–2040) skips absent assessments, then promotes eligible summary entries through one shared `wanting` list for model and rules. Same folder is a preference within `any-file`. `ReviewRoundsPolicy.IsBlocking` accepts blockers and bypass before #267 advice. `Execution/ReviewDecideSteps.BotApproveAsync` also checks raw open blockers. | Keep advice out of both pickers and persist the exception for status, route, approval and later rounds. Changing only `ReviewProxyAnchor.Pick` misses both model picks and blocking. |
| Existing advice already leaves `openMajors`. | `server/Infrastructure/Data/ReviewServiceStore.cs` (371–388) counts every open severity, separately counting `worth-advice`. `ReviewRunSummaryDto.Clean` subtracts below-bar and advice from open. `ReviewService.ToSummary` copies severities, but `ToDetail` omits the three lower severity counts. A posted summary sets `Posted=true` and can carry the review URL. | Assert list counts by run ID with a positive Major control. A zero on detail alone is vacuous. Test actual comments, placement and thread identifiers. |

## Decisions

**D-1. One scope decision in the existing verifier rule.** Pass required `inDiff` to `ReviewReviewSteps.VerifyOutcome`. Return the existing outcome name plus an optional advice flag as a small named tuple local to the application. Only the name goes into `VerifyDecision`. The flag is for Publish. Use the resolved repo policy and the surviving CID after folds. Share Publish's effective flag union (candidate, check and `AlsoChecks`) with Verify using the walk's cached `ChecksAsync` catalogue, once per batch. This keeps a check-only in-diff bypass from disappearing at Verify before Publish sees it. No new host lookup per finding, verifier question, workflow node, public field or stored output schema.

Apply the following rows in order. Let F be `FactsDropBelow ?? VerifyDropBelow` and W be `WorthSummaryBelow` (both default to 0.50).

| Candidate | Verify and publish |
|---|---|
| In the whole diff | Preserve existing outcomes, including unverified, bypass, ordinary #108 and opt-in #267. Keep inline advice, SARIF placement, nit cap and external-twin rules. |
| Outside, deterministic group | Preserve the existing code-proven finding and bar. Keep it in the summary if visible. It has no verifier rating authorizing a proxy. |
| Outside, numeric facts below F | Drop, including bypass. Keep scores, reasons and probability on the existing verify dropped-findings path. Never create a finding or post it. |
| Outside, numeric worth below W | Retain as nonblocking summary advice at every severity, including bypass and even when #267 is off. At facts 0.50 and worth 0.08 explain the low worth first. |
| Outside, facts absent or exactly F, or worth absent | Retain as nonblocking summary advice with an insufficient-evidence explanation. Missing facts keep the `unverified` diagnostic and existing failure/degradation accounting. Include refused, partial, skipped and continued-without-assessment paths. Never fabricate a probability. |
| Outside, facts above F and worth at least W | Normal policy, including bypass and any stricter #267 setting for ordinary Majors. Only eligible survivors can enter the existing proxy selection. |

For scored scope advice emit `advice`. Keep the existing `unverified` outcome whenever facts are absent. Equality at F is the conservative interpretation of the card's no-context example, since an exact tie carries no structured explanation. Equality at W qualifies for a proxy given sufficient facts. Using a blanket file ban would lose legitimate docs checks. Using only #267 would leave bypass and default policies exposed. Omit the optional `OutOfDiff` switch. A `post` escape would contradict the thread rule, and operators already set W per repo. Since raising W can now loosen approval, include `worthSummaryBelow` alongside `worthAdviceBelow` as `Loosen.Up` in `ReviewPolicyLayering.Gates`.

**D-2. Keep the verdict on the finding.** Reserve one engine-owned `out-of-diff-advice` flag alongside `ReviewOpenFindingCounts.WorthAdviceFlag` in `server/Application/Interfaces/IReviewServiceStore.cs`. Strip this reserved value from incoming reviewer and check flags at their union. Only the scope decision can set it. Preserve reported severity, check provenance, original location, scores and reasons. Do not reuse `worth-advice` for this exception. #267 has a different threshold and cannot override bypass or a blocker.

- Verify owns drops and its `Kept` list. In Publish, evaluate each survivor once before `AddFinding` using its assessment or an empty assessment when none was supplied. This also excludes a now-disproved bypass kept by a pre-upgrade Verify. Apply the returned flag once to new and reused unposted findings. Preserve available worth even if facts are absent. Never rewrite a completed Verify or an already posted finding. Keep decisions keyed by candidate identity, including when verifier duplicates fold.
- Use the normal round bar and nit budget to decide **visibility**. A bypass such as F6 can still be mentioned at 0.55 in round 2. The verifier caps that mention at summary advice. An ordinary below-bar entry stays stored only. Add scoped advice and unscored deterministic exceptions to the existing `verifierSummaryOnly` exclusion before `wanting`. Do not duplicate the policy in either picker. `WorthDemotedInline` only applies to real in-diff lines. No new proxy host, anchor JSON, proxy note, external comment or thread ID.
- Read the new flag before the bypass/blocker branches in `ReviewRoundsPolicy.IsBlocking`. In `BotApproveAsync` filter through that rule once, then choose the existing blocker-specific or general refusal message. Preserve #249. This is a narrow exception for a finding classified as outside advice. A genuine open blocker, an unrelated human-approval requirement and a normal bypass retain their existing gates. The advice survives carry-forward and policy changes without re-scoring.
- In the existing grouped EF query include this flag in `Advice`, exclude it from severity totals, and count a below-bar scoped row only in `BelowBar` for subtraction. Leave raw `Open`, legacy #267 semantics and finding status intact. For two visible scoped Majors expect open 2, advice 2, below bar 0, majors 0. Adding a real open Major yields open 3, advice 2, majors 1 and still blocks. No migration, extra query, per-run scan or detail DTO repair.

**D-3. Tell the author why.** In `ReviewFindingPlacementView.cs` use one server-written explanation in `Describe` and `NotInlineReason` ahead of generic worth, bypass and outside-diff wording. For example, “Outside this PR's diff and rated unrelated (worth 0.08). Listed as advice only.” Use invariant scores from publish evidence or the stored finding. Distinguish absent/at-floor evidence and #296's changed file with missing patch text. Never quote model prose as a policy decision. Respect below-bar, legacy and dry-run wording. Reuse the reason in `Execution/ReviewSummaryRenderer.cs` for one-line entries when details are disabled or suppressed for nits. Keep the existing details callback, escaping and byte budget. In `ReviewCarriedFindings.cs` give the persisted reason before the generic “below the approval bar” fallback. The run page already consumes `placementReason`.

## Implementation slices

### S1 — Commit the failing tests

Use the existing namespace `Antiphon.Tests.Review`. Make only the mechanical signature/tuple adaptation needed to compile the red tests in `Execution/ReviewReviewSteps.cs` and `ReviewVerificationTests.cs`. Both production call sites pass candidate membership. Old cases pass in-diff explicitly and keep their original assertions. The old decision ignores the new input until S2. Use the literal persisted flag in fixtures. The bounded `VerifyOutcome(` search finds only Verify, Publish and this test class. Migrate them together without a compatibility overload.

| ID | File and new method | Observable difference |
|---|---|---|
| V-1 | `tests/Antiphon.Server.Review.Tests/Review/ReviewVerificationTests.cs` · `C2651_Verifier_scope` | Pair in/out security and ordinary Majors at 0.50/0.08 and 0.90/0.08. Include explicit bypass below F. Outside currently returns kept. |
| V-2 | Same · `C2651_Evidence_boundaries` | Exercise equality, missing scores, repo overrides and legacy fallback. Pair at-floor and above-floor facts at worth 0.50. Include related bypass and stricter #267. |
| V-3 | Same · `C2651_Round_and_placement` and `C2651_Reasons` | Assert nonblocking at raise and carry, visible advice, real bypass/blocker controls, no inline upgrade and both reason surfaces including missing patch. Today a flagged security Major blocks and only the generic diff reason appears. |
| V-4 | `tests/Antiphon.Server.Review.Tests/Review/ReviewPolicyLayeringTests.cs` · `C2651_Loosening` | As for #267, a strict non-admin increase of W must be refused. Check a decrease and authorized increase too. |

Add one partial file `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.OutOfDiff.cs`. Reuse `WithProxyAnchorAsync`, `ScriptedPr`, `ScriptedReviewer`, `ScriptedCompletions`, `CidBefore` and the real executor and database. Match scores by candidate title/CID, independent of group order. Wait for the common successful `route` node with `WaitForNodeAsync` and assert its outcome before waiting for a green-only gate. Red must be an assertion on the wrong result.

| ID | New method and results | Engine witness |
|---|---|---|
| R-1 | `C2651_Merged_endpoint` (2 arguments, rules and model) | Follow `ReviewEndToEndApiTests.FixVerify.cs` for a small two-round scripted graph. H1 forked before B, both rounds record B. Merge B, then push H2 fixing the one round-one finding. Supply `B...H2` without the endpoint, an available changed blank line, and endpoint text at H2. Under `any-file` inject F6's security case (`SEED-0002`, confidence 0.55) and F9's ordinary case (0.75) on distinct foreign anchors in round 2, even if packs are clean. Score both 0.50/0.08. Require both survived, two explained summary entries, no second-round comments, no proxy metadata or picker request, success status, clean route and list counts from D-2. Today both get threads. |
| R-2 | `C2651_Mixed_placement` (1) | With `any-file` and inline advice enabled, only an in-diff security Major at the same 0.50/0.08 and a 0.90/0.50 stale-docs Major get threads, the latter on another file. A 0.90/0.08 ordinary Major outside the hunk of a changed file stays advice. Check actual anchors, stored flag, reason, list counts (3 open, 1 advice, 2 Majors) and blocking by the two legitimate rows. Include a reserved-flag input on a genuine finding. |
| R-3 | `C2651_Bypass_drop` (1) | Use `ScriptedReviewer.Respond` with explicit ABF security flags and facts below F. Check the outside entry on `/api/review-runs/{id}/findings/dropped` with evidence, no stored/thread copy and a check-only in-diff bypass control still inline. |
| R-4 | `C2651_Insufficient_evidence` (3 arguments) | At-floor facts with high worth, omitted worth, and no usable facts on a continued verify. Use an outside Blocker, one-line summary and available host. Require no proxy, nonblocking counts, clean route and actual bot approval with independent gates clear. Preserve unverified diagnostics. Today a thread blocks approval. |

Push S1 before CP-1 and CP-2. Keep each red result. Fix fixture or discovery errors on the red tree before implementation.

### S2 — Apply the decisions and rerun

Implement D-1 through D-3 in the named files. Update the policy comments in `server/Application/Settings/ReviewPolicySettings.cs` and count comments in `ReviewDtos.cs`. Document the scoped exception to D-21/D-35, the two thresholds, missing ratings and proxy behavior in [design](../../features/012-review-engine/design.md), [policy guide](../../features/012-review-engine/getting-started.md) and [API count notes](../../features/012-review-engine/api.md). Push before CP-3 and CP-4. Keep the decision pure and local. Without it Verify's dropped list and Publish's placement would each own a different matrix.

## Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) and [table](../../../tests/impacted-classes.json) apply for impact analysis. The proposed server and test paths resolve to 102 classes at this base, including layering, persistence model, fixture cleanup and test category checks, with no Windows-only row. No migration, public DTO shape, route, operation label, remote script function or statement budget changes. Existing readers include `ReviewVerifyUnitsTests`, `ReviewRoundsPolicyTests`, `ReviewFactsBlockTests`, `ReviewFindingPlacementViewTests`, `ReviewSummaryDetailsTests` and the ProxyAnchor, SummaryDetails, Dropped, ApprovalBar and CrossCheck partials. Preserve those contracts. Recompute impact on the Code diff for rc. Ordinary checkpoints select only directly changed classes and the new integration methods.

## Companion sequencing

- CARD-2652 owns `Execution/ReviewWalk.cs`, delta/intake and host compare completeness. It can proceed independently if scopes are separate. Sequence overlapping edits to `ReviewReviewSteps.cs`, shared fakes, review docs or the same test partial. No dependency on receiving a contaminated pack.
- CARD-2650 owns `ReviewDisputes.cs`, `ReviewThreadSync.cs` and resolution. Coordinate any `ReviewService.cs`, `ReviewRoundsPolicy.cs`, count, DTO or shared review test changes. A proxy host is never proof of original membership. This card leaves existing discussions untouched.
- CARD-2649 owns the combined local-git variants and golden case. Capture its baseline failures before the component fixes and run the combined green after all three. Its injected case must distinguish a summary mention from a thread and an open advice row from an actionable Major. Keep this card's scripted placement regression independently red even after #347.

## Known issues

Worth also measures materiality and intent. A low score can suppress a real but low-value outside finding. A missing score or exact facts tie may withhold a legitimate proxy. Keep the evidence visible. There is no historical backfill. A live PR may move after the walk read its diff. Use the existing iteration evidence and head safeguards. Do not refetch or rehash per finding. Outside writes to owned worktree or evidence paths remain unsupported.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). Each committed group has two Server batches. The unit project references Review, which uses Core and Persistence. The integration project references the server hosting those components. Exercise the real EF translation only there. Record the direct project graph and downstream closure for rc. No new project, client, browser, runner or live service batch.

| Rows and lane | Measurement basis excluding admission | Provisional phase and wall budget per tree |
|---|---|---|
| CP-1 / CP-3 · Any OS · Unit | [CARD-2579](2026-12-17-card-2579-plan.md#performance-budget) measured 69 small Review rows on Debian 12, 24 cores, load 4.27–61.81, analyzers off. Paired p95 312.48 s, build 288.47 s, driver 25.43 s. Paired sample `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`, load 39.52. Our roster is slightly larger. | About 6 min including build. Allow 7 s startup, 0.1 s data and 0.25 s body per case, 1 s teardown plus driver overhead. No web host, container, readiness, migration or clone. Private in-memory inputs per test. |
| CP-2 / CP-4 · Any OS · Integration, PostgreSQL | [CARD-2309](2026-12-19-card-2309-card-2316-paid-attempt-durability-plan.md#performance-budget) at `88ca9b71c07f171f93718624eb84505a56a9e514` and `30147c63ca5975f1c79393bd60596957d3b3c8d0`, Linux 24 cores, load 40–58 and 35–41. Builds 627/595 s, 14 cases in this class 91/56 s. Two samples are a proxy only. | About 13 min including build. Allow 20 s container/readiness, 25 s migration or template restore, 10 s clone, 20 s host/discovery, 7 s total data reset, 5 s per one-round body or 12 s per two-round body, 10 s teardown. Share the migrated template and guarded `Factory` once per process, serial `ReviewEndToEnd` reset, unique PRs and restored fake state in `finally`. |

Each red or green run costs about **19 min**, about 38 min for both commits before queues. No cross-SHA build reuse. Zero per-case child starts in setup, product or teardown on Linux and Windows. Account for the launcher, build drivers, test hosts and database bootstrap once per batch. Use in-process code host, messaging and model doubles. No product deadline is exercised. Keep existing cancellation and 60 s step bound, with no new sleep, timeout attribute or retry.

Target about twice p95 for unit build/driver (10 min/51 s), provisionally twice the integration build and fixture allowance (21 min/5 min). The runner shares one CLI override across builds and drivers in an After group. Use 21 min as the outer row ceiling, record the shorter targets separately under CARD-1404, and 38 min charged execution per group. Slot admission is separate, capped at 45 min per acquisition and by a 60 min hard wall per group. Exact-filter and Windows p95 are unknown. Under CARD-2651/1404 collect both trees and the first three comparable rc observations per OS, then refine near twice observed p95. Any expected or observed selection, row, batch or run over 30 min goes to Debug with evidence.

Retain ignored `.antiphon/checkpoints/<run-id>/` reports, TRX, logs and `ANTIPHON_TEST_PHASE_ROOT` timing data by method, group, source SHA, OS, load and host. Record slot waits and builds separately, phase durations, bounded HTTP polling, DB, filesystem, process and other call spans, wall time and unattributed remainder. Mark unavailable phases unknown.

### Checkpoints

Plan roster for the separate TestDesign stage. Keep one table at the end of the verification design when adding it. Both runner inventory and default routes returned 200. Both lanes are portable with current placement defaults. Omit runner and platform pins. At this base the two unit class prefixes match only the named classes, 13 existing results each. Four new verification methods and one policy method give 31. No existing `C2651_` prefix collides across the integration partials. Confirm identities and argument counts in fresh TRX, including both controls in mixed cases.

Run the two committed groups separately, S1 before any behavior change and S2 after the fix. For each group use this plan as `$plan`, its slice as `$slice` and committed HEAD as `$sha`.

```sh
scripts/antiphon checkpoints run --plan "$plan" --after "$slice" --expected-source-sha "$sha" \
  --row-timeout 21m --total-timeout 38m --hard-wall-timeout 60m \
  --total-timeout-override-reason "CARD-2651 two server batches at twice the 19 minute execution budget"
```

On exit 75 run `scripts/antiphon checkpoints wait --run <id> --expected-source-sha "$sha"` until terminal. Exit 4 means unrun. Preserve unedited CHECKPOINT lines and clean-source/build provenance per SHA. Reject missing methods, skips, fixture errors, build errors or timeouts as red proof. No extra suites or ordinary mutation runs.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.Review.Tests -> bin-c2651-unit-red/` | scope-unit-red | `/*/Antiphon.Tests.Review/(ReviewVerificationTests*)\|(ReviewPolicyLayeringTests*)/*` | V-1, V-2, V-3, V-4 | 26 passed, 5 expected assertion failures, 0 skipped | 31 | 6 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2651-engine-red/` | scope-engine-red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C2651_*` | R-1, R-2, R-3, R-4 | 7 expected assertion failures, 0 skipped | 7 | 13 |
| CP-3 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2651-unit-green/` | scope-unit-green | `/*/Antiphon.Tests.Review/(ReviewVerificationTests*)\|(ReviewPolicyLayeringTests*)/*` | V-1, V-2, V-3, V-4 | 31 passed, 0 failed or skipped | 31 | 6 |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2651-engine-green/` | scope-engine-green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C2651_*` | R-1, R-2, R-3, R-4 | 7 passed, 0 failed or skipped | 7 | 13 |
