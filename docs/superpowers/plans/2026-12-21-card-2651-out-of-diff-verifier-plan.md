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

## Verification design

### Inspection

Read against `4f6e0277b4a20a33974969014f610832b60b0397`. The methods in S1
are proposed. Keep their IDs, argument counts and the four imported rows.

| Bodies read | Boundary and witnesses |
|---|---|
| `ReviewVerificationTests`, `ReviewPolicyLayeringTests` including `Layer`, `ReviewVerifyUnitsTests` stale alert, partial and skipped answers and `VerifyWorld`, `ReviewPolicyLayering.Gates` | V-1, V-2, V-4, R-4. The old stale alert is **in** the diff. Its kept Major cannot prove the outside docs case. The layer helper grants permission by default. |
| `ReviewRoundsPolicyTests`, `ReviewRoundsPolicy`, `ReviewCarriedFindings`, `ReviewFindingPlacementView`, `ReviewSummaryDetailsTests.Render`, `ReviewSummaryRenderer.Findings`, `ReviewCompactSummaryWiringTests.World` | V-3, R-1, R-2, R-4. Posting, blocking, one-line rendering and approval are separate observations. |
| `ReviewWalk` range and check caches, `ReviewDiffAnchors.Locate`, `CollateAsync`, `ReviewCrossCheckDedupe` and both folds, `VerifyCoreAsync`, `VerifyOutcome`, `PublishAsync`, `ModelProxyPicksAsync`, both proxy pickers | V-1, V-2, R-1–R-4. Evidence runs from the original line and surviving CID through the common eligibility list to the received review. |
| `ReviewDecideSteps` route, human and bot decisions, `ReviewServiceStore.OpenFindingCountsAsync`, `ReviewService` counts, list, detail and placement mappings, `ReviewRunSummaryDto.Clean` | V-3, R-1–R-4. Use real PostgreSQL for grouped counts. A clean route alone cannot prove approval. |
| `ReviewEndToEndApiTests` reset, factory, PR walks and waits, ProxyAnchor, FixVerify, CrossCheck, Dropped, ApprovalBar, SummaryDetails, Publish helpers and PublishRecovery takeover, `ReviewEndToEndFakes`, `AntiphonWebAppFactory`, `TestDbFixture` | R-1–R-4. Share the guarded host and clone. The reset leaves PRs, completion hooks, host dictionaries and options alive. |

Coordinate with [CARD-2652](2026-12-21-card-2652-review-delta-base-merge-plan.md)
and [CARD-2650](2026-12-21-card-2650-out-of-scope-disputes-plan.md). Keep all
new integration code and private helpers in `ReviewEndToEndApiTests.OutOfDiff.cs`.
Consume the landed comparison contract. Leave the linked fakes, factory, walk,
common parsers, publish output shape and dispute fixtures alone. Sequence
overlapping guide, service or policy edits as above. Preserve CARD-2649's
pre-fix evidence before landing the component fixes.

### Delivery inventory

No new queue, retry, session input or change to delivery mechanics. The selected
content of existing awaited code-host writes changes. Use these receipts.

| Producer → recipient | Durable boundary, recovery and observation |
|---|---|
| Start or refresh → `ReviewWorkflowExecutor` → Verify → Publish | R-1–R-4 use the real queued run, claim and node commits. Read the latest top-level outputs in a fresh no-tracking scope by run, iteration and node. Join collate title/location to CID, then Verify decisions, kept IDs, drops and scores to the stored finding ID and key. R-3 also resumes an already eligible run with committed old output. Keep that execution ID and JSON unchanged. |
| Publish → PR review and review status | Join `PublishOutput.ReviewId` to `pr.AcceptedReviews` for this repo, PR and iteration head. Check actual body, comment paths, lines, returned IDs and final `pr.Status("antiphon/review", head)`. In round two select that receipt directly. `Receipt` assumes one review for the entire PR. A visible summary can have `Posted=true` and a review URL. Require null comment ID, thread ID and host JSON, no discussion link, proxy header or note for it. |
| Stored findings → route, list, human gate or bot → PR approval | Compare `RouteOutput.BlockingKeys`, list item, waiting gate and host approval SHAs/bodies and approval status. R-1 exercises an independent human requirement, R-4 actual approval. No credit for a request, outbox row, event or successful node alone. |

The host, reviewer, decisions, completions and messaging are in-process doubles.
The default workflow, API, executor, EF query and rendering are real. The PR
double records acceptance and supplies thread identities. There is no live
GitHub, broker or terminal claim. Busy-claim exclusion, a crash after Verify
commit and lease recovery are unchanged (`C2110_S1_pg_Expired_lease_resumes_from_committed_Verify_and_posts_once`).
No enqueue or failure-recovery branch changes. R-3 isolates what the resumed
consumer does with that committed payload.

### Proves it works now

**Unit · CP-1 then CP-3.** Keep the 26 existing results. Pass true for membership
in the old calls and compare the tuple's outcome. In new cases compare both
parts to literals. In the table, scope means exactly `out-of-diff-advice`,
ordinary advice means `worth-advice`, and a dash means no flag. Use internal
rows within the five methods. Put the specified red witness first.

| ID | Method | Inputs and decisive results |
|---|---|---|
| V-1 | `ReviewVerificationTests.C2651_Verifier_scope` | First outside security Major at 0.50/0.08 returns advice/scope (S1 kept/–). Pair outside and inside at 0.50/0.08 and 0.90/0.08 for security, mixed-case data-loss and ordinary Majors. Inside stays kept/–. Outside 0.49/0.08 drops even with bypass. Inside the bypass stays kept and ordinary drops. At 0.90/0.08 outside Nit, Minor and Blocker also return advice/scope. Derive bypass via IsBypass including a configured replacement category and a removed default. |
| V-2 | `ReviewVerificationTests.C2651_Evidence_boundaries` | First outside ordinary Major at 0.50/0.90 gives advice/scope (S1 kept). At 0.51/0.50 and 0.90/0.50 keep both ordinary and bypass. At 0.90/0.49 or 0.90/null return advice/scope. Null facts with absent, low or high worth give unverified/scope outside and unverified/– inside, with or without bypass. Change the reasons while keeping scores fixed. |
| V-3 | `ReviewVerificationTests.C2651_Round_and_placement` | First a scoped open security Major at 0.55 raised in round 2 is nonblocking (S1 blocks). It clears 0.65 by bypass, places SummaryOnly with the line outside and is advice. An ordinary 0.55 is BelowBar. Exercise scoped Blocker and ordinary 0.95 Major, open, will-fix and disputed, in rounds 2 and 3 after lowering W. Their decision survives both carry policies. |
| V-3 | `ReviewVerificationTests.C2651_Reasons` | First Describe on the scoped 0.50/0.08 security case must identify low worth, 0.08, outside scope and advice (S1 generic diff). Apply the same independent expectations to NotInlineReason, details, a one-line entry and a nit with details enabled. |
| V-4 | `ReviewPolicyLayeringTests.C2651_Loosening` | Resolve just worthSummaryBelow from 0.50 to 0.70 in a strict run layer with mayLowerGates false. Expect ForbiddenException naming the lowered gate and both values (S1 accepts). A decrease to 0.30 and an administrator increase to 0.70 must resolve to those values. |

For V-2 resolve the existing exact, wildcard and unmatched repo pattern.
Use legacy F=0.60, wildcard F=0.40 and exact W=0.80. At 0.55/0.90 exact
and unmatched drop, wildcard keeps. At 0.90/0.70 only exact gets scope.
With W=0.50 and #267 at 0.70, 0.90/0.50 outside gives ordinary advice for
a Major, kept for bypass and Blocker. At 0.90/0.08 scope wins outside.
Retain inside #108 summary-only and #267 inline-advice controls.

For V-3 remove only the marker to show the open Blocker, bypass below the
bar and above-bar Major block. Check #249 and closed statuses separately.
Call `BotApproveAsync` directly on the compact wiring walk pattern with
`ReviewTestPort.For<IReviewWalkStore>` supplying tracked rows. Put a scoped
Blocker first, an actionable Major second and an actionable Blocker third.
Require refusal naming the third key, then the second when the third closes,
and zero approvals. The normal graph stops at route for these controls.

Use `ReviewCarriedFindings.Of` on a shown, above-bar scoped row and require a
scope reason instead of the generic approval-bar fallback. Exercise stored
scores without publish evidence, missing ratings, at-floor facts with high
worth, and #296 missing patch text on a changed file. Require insufficient
evidence where appropriate, no invented zero or copied reason sentinel, and
no claim the PR omitted a file when the host omitted its patch. Preserve
below-bar, legacy and dry-run wording. Render like `ReviewSummaryDetailsTests`
with inline advice on. Check one explanation per scoped entry, unchanged
unflagged entries, escaped literal content and whole records within the UTF-8
budget on fallback.

### Guards the regression

**Integration · CP-2 then CP-4.** Use unique PR numbers 265101–265108
(including one seeded continuation), distinct SHAs for mutable inputs and
the existing serial reset. Save and restore changed options, capabilities,
callbacks, file contents and comparison entries in `finally`. Scope any
request capture to the run and iteration. Keep the model cache off. Use
`WithProxyAnchorAsync("any-file", ...)`, normal posts, #267 off, default
approval and reviewer-confidence bars. Require the assigned non-shadow
checks and both verifier questions per candidate. Match the title in the
findings input with `CidBefore`, then answer that CID via `VerifyAnswer`.
Use disjoint titles and answer any semantic pairs as different. ABF flags
are comma-separated. Preserve the checks section when using `Respond`.

Use `WaitForNodeAsync(client, id, iteration, "route")` to read the
received review and outputs **before** waiting on a branch. Assert the
route outcome before a gate wait. On the findings branch wait for
AwaitingFixes. Never wait for a failed-continued node to succeed.
Match `GET /api/review-runs` by run ID. Counts below are
**open / advice / below bar / blockers / majors / minors / nits**.

| ID | Method and arguments | First S1 failure and required S2 result |
|---|---|---|
| R-1 | `ReviewEndToEndApiTests.C2651_Merged_endpoint` (rules, model) | Two kept verdicts → two advice verdicts. Assert (model requests, received comments) for round two goes from (0,2) or (1,2) respectively to (0,0). Count 2/2/0/0/0/0/0, clean route, zero blocking keys and Success. |
| R-2 | `ReviewEndToEndApiTests.C2651_Mixed_placement` | The security row keeps a forged marker → zero markers on it. Model input includes the unchanged line → only stale docs. Exactly two threads, one summary, 3/1/0/0/2/0/0. Route findings with exactly the security and docs keys, review Failure and no approval. |
| R-3 | `ReviewEndToEndApiTests.C2651_Bypass_drop` | The wrong findings are disproved → only the outside explicit bypass drops at Verify. The primary and folded check-only controls stay inline and block. |
| R-4 | `ReviewEndToEndApiTests.C2651_Insufficient_evidence` (tie, missing-worth, continued) | No scope marker → one on the Blocker. One received proxy comment → zero in each case. One explained Blocker summary, 1/1/0/0/0/0/0, Success, clean route and one bot approval on this head. |

**R-1 · injected endpoint.** Build the small `ScriptedPr.Commits` graph
`A → H1`, `A → B`, `M(H1,B) → H2`. B alone adds `api/Endpoint.cs`.
Open at B,H1 and set `MergeBase = A`. Only a small C# test file changes in the
PR. Report one real inline Major on it, wait for AwaitingFixes and capture
the thread. Call `MergeBaseIn(B, M)` then `Push(H2, …)` before one refresh.
Supply the fixed line and cite it as in FixVerify. Require the first
finding Fixed, both iterations pinned to B, their different heads and
the old thread intact.

Populate `Heads` for the two whole diffs and `Ranges` for B→H1, B→H2,
H1→M, H1→B, M→H2 and H1→H2. The endpoint occurs in H1→M, H1→B
and H1→H2 only. Supply complete `PrComparisons` for H1...H2,
B...H1 and B...H2 with (merge base, ahead, behind) respectively
(H1, 3, 0), (A, 1, 1) and (B, 3, 0). Leave a changed blank line and
a second free host in the test file clear of the round-one thread.
Serve two distinct endpoint anchors at H2. Always inject F6 from security
(SEED-0002, 0.55) and F9 from correctness (SEED-0001, 0.75) in round two.
These are incident names. Resolve real keys by title. Assert two collated
outside lines and two 0.50/0.08 assessments, even with clean packs.

Keep both in Kept. Check their distinct keys, scores, reasons, severity,
original location and one scope flag each. Only F6 bypasses. Require two
explained low-worth entries in the accepted summary, empty Inline, Proxied
and ProxyHosts and no new thread. In the model case also set external
contract to 0.90 for round two and require the independent ApprovalGate
with that reason and no bot approval. For rules keep it at 0.10 and
wait for MergeGate.

**R-2 · mixed publication.** Enable WorthDemotedInline. Use a right-side
context line in `src/Lease.cs` for security at 0.50/0.08, an unchanged
line of that file outside the hunk at 0.90/0.08 for the ordinary Major
and a real head-only `docs/lease.md` anchor at 0.90/0.50 for stale docs.
Give the genuine security finding an incoming `out-of-diff-advice` via
ABF. Require the marker in Collate and its absence on the stored row.
Check security survives and the thread uses the real context line.
Follow CrossCheck for one additional in-diff
Minor from SEED-0006 whose low-worth answer names the docs CID as its
duplicate. Require merged on that input, the survivor's outside location,
0.50 worth, AlsoChecks and one docs finding. Only the unchanged code line
has the scope flag, summary placement and an explained placementReason.

In both model scenarios record the `ReviewProxyModelPicker.Marker` calls.
Offer valid choices even for S1's extra questions. Use `ProxyCandidateLine`
to return distinct free IDs with probability 0.80 and confidence 0.90.
Inspect the actual question subjects, independent of order. R-2 must ask
once for docs alone. Choose a test-file line different from the rules'
first choice. Match the real location in the proxy note and the chosen
path, line, model and probability in the stored host. Join both accepted
comments to their own external IDs. A fallback-only implementation fails.

**R-3 · bypass sources and replay.** At 0.10/0.90 give an outside
SEED-0001 Major explicit `flags: security`. Pair it with an in-diff
SEED-0002 Major without reviewer flags and a separate in-diff ordinary
Major merged at collate with a weaker SEED-0002 report as in CrossCheck.
Use different files for the two surviving inline anchors. Check the latter
has security only via AlsoChecks. Require the outside title alone among
verify drops on `/api/review-runs/{id}/findings/dropped`, with original
line, confidence, both reasons, both scores and probability 0.10. Check
its absence from Kept, storage and the entire accepted review. Distinguish
the collate drop. Both controls have security and bypass set.

Within R-3 use one additional `PostFixtureAsync` walk with `PublishGraph`,
rules enabled and a committed old Verify that kept all the following
outside CIDs. Seed `run.Findings` via `arrange`, matching round, file,
anchor and check. Start the unposted row without flags or scores.
Read the same producer after the walk. This graph parks at await-fixes,
so use the receipt, database and list here, never its route.

| Old input | Required consumer evidence |
|---|---|
| Disproved security bypass at 0.10/0.90 | No new finding, comment or summary mention even though old Kept includes it. |
| Unposted open Minor, 0.90 confidence, refused facts and 0.80 worth in a partial answer | Same ID, one marker, null facts, retained worth and explained summary. |
| New Nit, 0.30 confidence, 0.90/0.08 | Stored below-bar only, no post, no second subtraction as advice. |
| Already posted Major with original scores and thread IDs, now paired with low worth | Preserve identity, scores, flags and thread. No second submission for it. |
| `ReviewFileConventions.Group` Minor above bar, no assessment | Unflagged, summary only and still blocking by normal policy. |
| Eligible docs Major, 0.90/0.50 | The only new thread, with a rules host and the original docs location. |

Require 5/1/1/0/2/1/0. This gives the grouped query a positive lower-severity
control and tests below-bar overlap without changing the incident counts.

**R-4 · approval.** Use a high-confidence ordinary outside Blocker with a
free host and SummaryOnlyDetails off. Return 0.50/0.90, 0.90 with worth
omitted, or refuse the sole facts answer on the only chain entry. The
first two Verify outputs are scored advice. The last must be FailedContinued
with the no-answer diagnostic, Verified false, unverified decision, Kept
intact and no assessment. An all-refused reply cannot supply a partial
score, hence the separate R-3 continuation. Check nulls in storage, the
scope flag and the one-line insufficient-evidence reason in every applicable
surface. Keep checks clear, blast radius low and the reviewer active.
After clean route require no human gate, checks passed or none, then
MergeGate. Assert the received approval SHA and body naming the Blocker,
successful bot node, approval status and list clean=true after checks.

### Guard inventory

| ID | Decision and protected behavior | Control |
|---|---|---|
| G-1 | D-1 keeps in-diff semantics. | PC-1 |
| G-2 | D-1 drops disproved outside bypass before worth or exemption. | PC-2 |
| G-3 | D-1 caps low worth even with strong facts and bypass. | PC-3 |
| G-4 | D-1 requires facts strictly above F to authorize a proxy. | PC-4 |
| G-5 | D-1 preserves unverified and scopes missing facts. | PC-5 |
| G-6 | D-1 requires numeric worth. | PC-6 |
| G-7 | D-1 includes equality at W. | PC-7 |
| G-8 | D-1 respects repo facts overrides before the legacy floor. | PC-8 |
| G-9 | D-1 protects W increases from unauthorized layers. | PC-9 |
| G-10 | D-1 Verify uses original line membership. | PC-10 |
| G-11 | D-1 Verify honors the full bypass union including folded checks. | PC-11 |
| G-12 | D-2 only the engine grants the reserved marker. | PC-12 |
| G-13 | D-2 Publish uses the surviving candidate and its evidence. | PC-13 |
| G-14 | D-2 Publish applies scope to new outside findings. | PC-14 |
| G-15 | D-2 absent assessment cannot authorize placement or blocking. | PC-15 |
| G-16 | D-2 consumer rejects old disproved survivors before insertion. | PC-16 |
| G-17 | D-2 unposted reuse persists the decision and available scores. | PC-17 |
| G-18 | D-2 preserves already posted evidence. | PC-18 |
| G-19 | D-2 unscored deterministic findings retain their bar without a proxy. | PC-19 |
| G-20 | D-2 one exclusion protects rules and model before selection. | PC-20 |
| G-21 | D-2 eligible outside findings still reach a picker. | PC-21 |
| G-22 | D-2 persisted advice precedes bypass and Blocker on every round. | PC-22 |
| G-23 | D-2 genuine bypass still blocks even below the bar. | PC-23 |
| G-24 | D-2 bot refuses a real blocker by its own key among mixed rows. | PC-24 |
| G-25 | D-2 bot can approve over a scoped Blocker. | PC-25 |
| G-26 | D-2 visible scoped rows count as open advice. | PC-26 |
| G-27 | D-2 severity totals exclude only the scoped exception. | PC-27 |
| G-28 | D-2 below-bar rows subtract once. | PC-28 |
| G-29 | D-3 low worth explains the incident even at the facts floor. | PC-29 |
| G-30 | D-3 carry retains the actual cause. | PC-30 |
| G-31 | D-3 one-line summaries retain the reason when details cannot show it. | PC-31 |

### Positive controls

**31 guards, 31 mapped, 0 missing, 0 duplicate PC maps.** One compiling
variant per row. All are `higher-tier-required` (`binding-missing`),
**binding required after Code**. Code runs V/R only. Review judges the
ordinary evidence and design before land. Post-land Mutation owns every
control and discovery. Bind at confirmed O and L=`O.VerifiedSourceSha`
per the [mechanical contract](../../mechanical-pc-contract.md). Bind the
unique production edit, allowed file, byte preimages and hashes, exact
commands, case identities, assertion sites and companions at L. Only a
bound eligible pack can run mechanically.

Use the exact method filters below against the corresponding CP-3 or CP-4
project. Name the decisive assertions with the labels shown. After checking
fixture inputs, start R-1 through R-4 with `endpoint-verdicts`,
`trusted-marker`, `verify-drops` and `blocker-marker` respectively.
Check picker subjects before comments, counts before gate effects and
each named assertion before dependent checks. Run all arguments of each
selected method. Each baseline and restored phase must exit 0 with all
cases green. The mutant must exit 1 with only the listed reds.
One execution and one red unless stated. R-1
executes both and both fail. R-4 executes three, with the explicit outcomes
below. No skips. Build failures, wrong rosters, timeouts and incidental
exceptions cannot satisfy a control.

| PC | Compiling defect and reachability | Exact filter | Decisive assertion, correct → mutant |
|---|---|---|---|
| PC-1 | Apply VerifyOutcome's outside branch inside too. #267 is off. | `/*/*/ReviewVerificationTests/C2651_Verifier_scope` | `inside-security` kept/– → advice/scope at 0.50/0.08. |
| PC-2 | Let outside bypass skip the below-F drop and return kept. | `/*/*/ReviewVerificationTests/C2651_Verifier_scope` | `disproved-bypass` 0.49/0.08 dropped → kept. |
| PC-3 | Restrict the outside low-worth rule to ordinary candidates. Above F there is no tie fallback. | `/*/*/ReviewVerificationTests/C2651_Verifier_scope` | `strong-facts` security 0.90/0.08 advice/scope → kept/–. |
| PC-4 | Admit a facts tie to normal policy. Worth is high and the drop stays strict. | `/*/*/ReviewVerificationTests/C2651_Evidence_boundaries` | `facts-tie` advice/scope → kept/–. |
| PC-5 | Return unverified without the marker for absent outside facts. | `/*/*/ReviewVerificationTests/C2651_Evidence_boundaries` | `no-facts` unverified/scope → unverified/–. |
| PC-6 | Treat absent worth as sufficient with high facts. | `/*/*/ReviewVerificationTests/C2651_Evidence_boundaries` | `no-worth` 0.90/null advice/scope → kept/–. |
| PC-7 | Change the outside low-worth comparison from less than to less than or equal. | `/*/*/ReviewVerificationTests/C2651_Evidence_boundaries` | `worth-tie` 0.51/0.50 kept/– → advice/scope. |
| PC-8 | Use VerifyDropBelow alone for outside drops. Only wildcard has an explicit F. | `/*/*/ReviewVerificationTests/C2651_Evidence_boundaries` | `repo-floor` wildcard 0.55/0.90 kept → dropped. |
| PC-9 | Remove worthSummaryBelow from ReviewPolicyLayering.Gates. No other gate changes. | `/*/*/ReviewPolicyLayeringTests/C2651_Loosening` | `raise-worth` expected ForbiddenException → no throw. |
| PC-10 | Pass true only at the VerifyCoreAsync decision. Publish can still correct placement. | `/*/*/ReviewEndToEndApiTests/C2651_Merged_endpoint` | `endpoint-verdicts` both advice → both kept in each variant. |
| PC-11 | Omit AlsoChecks from the effective flag union. The folded survivor has no independent bypass. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `verify-drops` outside title alone → also folded survivor. |
| PC-12 | Retain the incoming reserved value at flag union. The real security line cannot earn it. | `/*/*/ReviewEndToEndApiTests/C2651_Mixed_placement` | `trusted-marker` stored scope count 0 → 1 on security. |
| PC-13 | Select original collated candidates for Publish despite a verifier fold. Kept still names the docs CID. | `/*/*/ReviewEndToEndApiTests/C2651_Mixed_placement` | `docs-provenance` SEED-0006 present → absent in AlsoChecksByFinding. |
| PC-14 | Force in-diff only at Publish's decision. Verify still records both advice decisions. | `/*/*/ReviewEndToEndApiTests/C2651_Merged_endpoint` | `endpoint-markers` scoped keys 2 → 0 in each variant. |
| PC-15 | Skip scope classification only when the assessment entry is absent. | `/*/*/ReviewEndToEndApiTests/C2651_Insufficient_evidence` | `blocker-marker` 1 → 0 for continued alone. One red, tie and missing-worth green. |
| PC-16 | Admit dropped candidates at Publish. Only the earlier producer still has such a CID in Kept. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `old-disproved` stored copies 0 → 1 on replay. |
| PC-17 | Write worth only when facts are numeric on an unposted row. The reused row starts without scores. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `partial-worth` same Minor's stored worth 0.80 → null. |
| PC-18 | Allow a posted match to update its stored scores. Seed its old worth at 0.90. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `posted-worth` original 0.90 → 0.08. |
| PC-19 | Remove only the deterministic outside proxy exclusion. Leave the bar and normal advice intact. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `convention-thread` accepted comments for that key 0 → 1 with spare hosts. |
| PC-20 | Delete the verifierSummaryOnly exclusion from wanting. Both non-nits clear the posting bar and have free lines. | `/*/*/ReviewEndToEndApiTests/C2651_Merged_endpoint` | `endpoint-threads` (asks, comments) (0,0) → rules (0,2), model (1,2). |
| PC-21 | Restrict wanting to findings with a changed file of their own even under any-file. Docs have none. | `/*/*/ReviewEndToEndApiTests/C2651_Mixed_placement` | `picker-subjects` docs alone → empty. |
| PC-22 | Move the scope exemption below the early Blocker/bypass return in IsBlocking. Default approval applies. | `/*/*/ReviewVerificationTests/C2651_Round_and_placement` | `scope-blocking` round-two scoped security false → true. |
| PC-23 | Remove bypass from that early return. The unmarked 0.55 Major misses 0.65. | `/*/*/ReviewVerificationTests/C2651_Round_and_placement` | `real-bypass` blocking true → false. |
| PC-24 | In BotApproveAsync choose the first blocking row before looking for the specific blocker. The Major comes first. | `/*/*/ReviewVerificationTests/C2651_Round_and_placement` | `real-blocker` D-21 refusal naming third → general refusal naming second. |
| PC-25 | Restore the raw open-blocker veto in BotApproveAsync alone. Default approval, no human hold and onFailure continue reach MergeGate. | `/*/*/ReviewEndToEndApiTests/C2651_Insufficient_evidence` | `approved-head` one matching SHA → empty for all three, three red. |
| PC-26 | Count only legacy worth-advice in the EF Advice aggregate. Neither endpoint row has that flag. | `/*/*/ReviewEndToEndApiTests/C2651_Merged_endpoint` | `endpoint-advice` list openAdvice 2 → 0 in both variants. |
| PC-27 | Remove the scope exclusion from EF Majors. Read list after all three rows commit. | `/*/*/ReviewEndToEndApiTests/C2651_Mixed_placement` | `real-majors` list openMajors 2 → 3. |
| PC-28 | Include below-bar scoped rows in EF Advice too. Only the replay Nit overlaps. | `/*/*/ReviewEndToEndApiTests/C2651_Bypass_drop` | `count-once` (advice, below) (1,1) → (2,1). |
| PC-29 | In the placement explanation prefer tied facts to numeric low worth. | `/*/*/ReviewVerificationTests/C2651_Reasons` | `incident-reason` low worth 0.08 → insufficient evidence. |
| PC-30 | Fall through to the generic approval explanation in ReviewCarriedFindings. Use an above-bar Major without a facts hold. | `/*/*/ReviewVerificationTests/C2651_Round_and_placement` | `carry-reason` scope reason → below the approval bar. |
| PC-31 | Remove the scoped one-line suffix in ReviewSummaryRenderer, retaining the details callback. | `/*/*/ReviewVerificationTests/C2651_Reasons` | `short-reason` one explanation → zero with details off. |

For each variant use fresh baseline, break/red, restore/green directories,
forced verified builds and fresh TRX. Follow the contract's restoration,
loaded-output and final source checks. Store evidence outside the snapshot.
No source commits there. For CP-4 methods bind a custody-compatible isolated
PostgreSQL fixture first. Ordinary server2 Testcontainers availability says
nothing about SourceLanding, where the nested socket is unavailable. Use
only local inherited children with snapshot access. Report a missing backend
as prerequisite-missing and outstanding. Never substitute a mock count or
credit a fixture failure.

### Out of scope

CARD-2652 proves which paths enter packs. CARD-2650 proves dispute and
resolution behavior on existing threads. CARD-2649 owns the local Git walk
and golden case. No historical backfill, model-quality inference, client
change, live delivery, new provider question or extra suite. Preserve
unrelated SARIF, external-twin, nit-budget and #267 contracts. Repeating
Git, file, hash or host checks on unchanged owned inputs is complexity.
Outside writes to owned paths remain unsupported.

### Existing tests affected

The CARD-1782 lookup on the 14 planned paths reproduced 102 classes,
no Windows filter. The four direct table kinds select `C1729LayeringGuardTests`,
`AppDbContextModelTests`, `TestFixtureCleanupGuardTests` and
`TestLaneCategoryGuardTests`. In addition to the readers above, retain
`Phase9ReviewServiceStoreTests`, `ReviewCarryForwardTests`,
`ReviewApprovalBarTests`, `ReviewRunQueryTests`, `ReviewChasersTests`
and `ReviewOutboxNodeEffectsTests` for rc impact analysis. No migration,
public DTO shape or route, operation label, remote script function or
statement budget change. Only the two named Unit classes and the new
integration partial enter ordinary verification.

### Cost

- **Code floor 38 minutes** = 2 × (6 Unit + 13 Integration) on the exact
  filters below. Estimate per tree 5.5 + 10.5 minutes build and 0.5 + 2.5
  minutes for drivers including setup and teardown. The extra seeded walk
  adds about 5 s inside that allowance. Keep the phase budgets, sample
  provenance, measurement gaps and collection plan above. The imported
  estimates are single-pass costs. Twice the paired Unit p95 is 10.42 min,
  twice the largest paired integration proxy is about 24 min. Use the
  shared 21 min build/driver limit and separate phase targets above.
  Derived total is 86 min for the whole table or 48 min per selected slice.
  The command records the override to 38 min per slice, twice its 19 min
  cost. Slot wait is separate under the 60 min hard wall.
- **Mutation floor 894 minutes** = 15 Unit × 3 × 6 + 16 Integration ×
  3 × 13 on the method filters above. Allow 298 min for fresh baselines
  and 596 for mutant and restored phases, including all argument cases.
  One independent build and run per phase, never a single long selection.
  **Combined floor 932 minutes**, excluding authoring, binding, queues,
  discovery, reporting and reruns. Send any selection, row, batch or run
  expected or observed above 30 minutes to Debug with timings.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)
  1–4.** Every result starts 0/0/0 children in setup/product/teardown
  including helper launches, Linux and Windows, so 0 s Windows launch
  surcharge. Charge drivers, hosts and container startup once per batch.
  One assembly template, one guarded class host with its own clone. Seed
  tiny hunks, a head-only file and direct rows. Only R-1 needs the five
  commits and two iterations to expose the merge and a real fixed key.
- **5–8.** No product timer decides an assertion. Use fixed time on the
  direct walk, existing bounded node and gate waits on HTTP, and immediate
  scripted responses inside template deadlines. No sleep or new timeout.
  Exercise host intent in process, with no CLI contract. Share the cached
  catalogue and whole diff. Key assessments and receipts by identity.
  Repeated candidate scans per finding and pairwise dedupe can quadruple
  on doubling input. Keep fixtures bounded and add no per-finding queries.
- **9–12.** Independent unit cases own their policy, rows and services.
  The shared host, fake state and singleton options require width one
  under ReviewEndToEnd. No per-test process limiter is needed. Four cold
  builds have distinct project or SHA inputs. Grouping both Unit classes
  saves two builds, about 11 minutes at the budgeted rate. No further
  sharing across commits. Verify exact expanded TRX identities against
  the roster. No missing ordinary seam. Exact-filter and Windows timings
  remain provisional under CARD-1404.

### Checkpoints

Keep both portable lanes unpinned. At this base the two unit prefixes
match only the named classes, 13 existing results each. Four verification
methods and one policy method give 31. The integration prefix is unused.
Its four methods expand to 2 + 1 + 1 + 3 = 7. Internal cases and the
seeded walk add no TUnit results. Min is the `--min-executed` floor.
Keep each row's fresh `rows/CP-n/run.trx` with the report.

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
| CP-2 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2651-engine-red/` | scope-engine-red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C2651_*` | R-1, R-2, R-3, R-4 | 7 expected assertion failures, 0 skipped | 7 | 13 |
| CP-3 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2651-unit-green/` | scope-unit-green | `/*/Antiphon.Tests.Review/(ReviewVerificationTests*)\|(ReviewPolicyLayeringTests*)/*` | V-1, V-2, V-3, V-4 | 31 passed, 0 failed or skipped | 31 | 6 |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2651-engine-green/` | scope-engine-green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C2651_*` | R-1, R-2, R-3, R-4 | 7 passed, 0 failed or skipped | 7 | 13 |
