# CARD-2609 · Post one approving review for a person's gate decision

**Master already contains the fix for GitHub #343.** Commit `6728e68525fdf468045ba9907fcc663faa528c77` is in the task base and fetched master `aef1d48626da4e646fa1bebd9cda99356fae3aa0`. On 2026-12-18, `GET /api/version` returned `8f8c2f3ad3412607d5dd96abb8aa67253b2af733`. That build still has the reported behaviour. The incident SHA and effective repo policy are unknown.

**Smallest remedy for the reported PRs.** Once a release containing #343 is active, set `Review:Policy:Repos:<owner/repo>:GateApprovePostsReview` to `review` for repos that want the bot's vote. Verify the effective policy on a fresh run and compare its reviewed SHA, `gateReview` result and GitHub review. A run already at `await-merge` has passed the approval step. An eligible reviewer can approve that PR on GitHub. No replay, deployment or configuration change in this task.

## Root cause and ground truth

On the serving SHA, `server/Application/Review/Execution/ReviewDecideSteps.cs:740-750` writes a success status and an approval record. Only the bot path calls `ApproveAsync` at line 382. A status and decision comment leave the required review outstanding. Lines 609–610 offer Merge with a generic reason. `server/Application/Review/Execution/ReviewBranchSteps.cs:174-183` has no approval-specific refusal handling. `server/Application/Review/Workflows/pr-review.yaml:45-46,59-67` continues to `await-merge` after the 405.

The following lines refer to the task base. Application paths below are under `server/Application/Review/` unless qualified.

| Card assumption or requirement | What the code does |
|---|---|
| A person's Approve sets only the status. | `ReviewWorkflowExecutor.cs:415-422` applies non-merge approvals. `Execution/ReviewDecideSteps.cs:828-851` sets the status, excludes a deciding GitHub review (#334), calls `ReviewGateApprovalReview.PostAsync` and stores `ApprovalRecord.GateReview`. `Execution/ReviewGateApprovalReview.cs:35-86` includes the person, gate, reasons and available run link. `server/Infrastructure/Review/GitHubCodeHost.cs:1311-1314` sends `APPROVE` with the reviewed `commit_id`. |
| Posting needs a new switch. | `server/Application/Settings/ReviewPolicySettings.cs:348,647,823`, `ReviewPolicySettingsValidator.cs:76,141` and `Execution/ReviewWalk.cs:220-225` already support root, repo and stamped layers. Unset means `none`. See [the gate contract](../../features/012-review-engine/getting-started.md#73-the-gates). |
| The merge gate gives no advance warning. | `GitHubCodeHost.cs:1358-1403` reads `reviewDecision`, rulesets and protection. `Execution/ReviewDecideSteps.cs:630-643` adds an unmet requirement and PR URL to the gate reasons and run warnings. `client/src/features/review/run/GatePanel.tsx:287-289` renders the reasons before Merge. The displayed count is the threshold and can overstate the shortfall for partial approvals. |
| The 405 disappears. | `Execution/ReviewBranchSteps.cs:187-220` recognizes the approving-review message in a thrown or returned refusal, records the reason and remedy on the run and posts a PR comment. `ReviewWorkflowExecutor.cs:534-550` retains the warning on continuation. Other merge failures keep their own handling. |

## Decisions

- **D-1 · Keep the opt-in and warning.** Only eligible bot votes count. Some branches still require a code owner or more votes. Keep Merge available because approvals can change. A global default change would affect every repo. Posting again in the decision endpoint risks duplicates. Routing through `BotApproveAsync` would reapply bot-only blockers to a person's accepted risk.
- **D-2 · Require a person before posting.** An overlay can mark a gate optional. When switched off, `Execution/ReviewDecideSteps.cs:622-623` emits `approve` with `GateSkipped` and no deciding person. Lines 832–848 can then post as “a human”. Allow the review only for the matching recorded approval with a nonblank `DecidedBy` and no deciding host review. Use the existing gate lookup (`server/Infrastructure/Data/ReviewWalkStore.cs:69-72`) and match the execution's `GateOutput.GateId`. Keep the status, edge and saved approval behaviour. The fallback display name cannot authorize a review.
- **D-3 · Treat a truncated lookup as unknown.** `GitHubCodeHost.cs:1332-1350` returns null after ten full pages without a match. A retry could duplicate an approval on page eleven. After searching the last allowed page, throw `CodeHostException` with `TooLarge` if it is full and unmatched, following `ListApprovalsAsync` at lines 1759–1762. Keep short-page misses and the existing bound. Even at exactly 1,000 unmatched entries this leaves approval to a person. Bot approval, dry-run publication and dismissal share this lookup and will also see the error.

## Failure and retry behaviour

- The decision API keeps the viewer and repository permission checks, single winning decision and moved-head conflict (`ReviewService.cs:3721-3734,3821-3855`). An unchanged `bot-round-limit` → `human-review` may approve with the recorded reasons. A held gate behind a push returns `409 review_gate_head_moved`. A later move seen by the executor suppresses the review. Never retarget the write or reapprove on a push. Stale reviews remain subject to branch protection.
- A saved `ApprovedSha` ends replay. Before that save, look up the posting identity's `APPROVED` review on the same PR and SHA. Reuse it even across runs. Another login or head does not match. The lookup covers a prior write visible on retry, without guaranteeing atomicity across independent simultaneous runs.
- Dry runs, missing PRs and unsupported hosts send no approval. The bot needs PR write permission. A failed lookup or approval POST, including 403, leaves the human decision intact and records why in `gateReview`. Keep the separate `StatusesRequired` rule. A denied protection read leaves ruleset evidence usable. An unavailable requirement read is logged. A refused PR comment leaves the 405 explanation and a warning on the run (`Execution/ReviewGateSummary.cs:411-430`).

## S1 · Limit the existing approval write

Commit the two test files below first. After red, implement D-2 in `server/Application/Review/Execution/ReviewDecideSteps.cs` and D-3 in `server/Infrastructure/Review/GitHubCodeHost.cs` together. Use the recorded gate kind and reasons directly, remove the redundant `GateReasonsOf` fallback and preserve host attribution. No workflow, schema, API, UI or CI-watch changes.

Use `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.GateApproveReview.cs` for the decision path. Each new method runs once.

| ID | Method | Evidence |
|---|---|---|
| V-1 | `C2609_skipped_gate_posts_no_approval` | Set `human-approve.params.optional` in a run overlay, switch the node off for this repo and enable `review`. Verify the gate passed without a person and zero reviews landed. Today it posts one. |
| R-1 | `C2609_round_limit_approval` | One blocking finding, limit one and `review` via run policy override. Approve at `human-review` and verify one named review on the reviewed head with the limit reason. |
| R-1 | `C2609_existing_bot_approval` | Seed the host approval before the executor records it. Expect one total, zero new posts and the already-approved reason. |
| R-1 | `C2609_review_forbidden` | Script `ApproveFailure` 403 on a PR requiring one approval. Check the recorded reason, successful status and warning before Merge. |
| R-2 | Existing `C343_` cases at lines 22 and 64 | Protected merge success and default warning plus 405 on run and PR. |

In `tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs`, **V-2** adds `C2609_incomplete_approval_history` using `Bound` and `FakeHandler`. Ten full unmatched pages must produce `TooLarge` instead of today's null. Include a last-page hit and a short-page miss. **R-3** retains the requirement and posting-identity tests at lines 1450 and 1485.

## Performance budget

The [performance standards](../../test-performance-standards.md) apply to both Server lanes. `Antiphon.Tests` references Server, which consumes the linked Review sources over Core and Persistence. No dependency change. The [checkpoint costs](#cost) refine the original 13 min per source group by sharing one driver across the Integration and Unit methods.

- **Calibration.** [CARD-2601](2026-12-18-card-2601-plan.md#performance-budget) measured 21 nearby Linux integration rows on 24 cores at load 4.3–61.8, p95 build 804 s and driver 140 s, paired 924 s at `2a4ae92ec28e5759b9a22cfb2edb71e83a8ad24c`. [CARD-2225](2026-12-12-card-2225-remainder-plan.md#cost) reports two driver samples each for this integration class and a same-project neighbour, p95 142 s and 66 s. Exact selection and Windows costs are provisional under CARD-2609/CARD-1404. Recalibrate from red, green and the next three comparable rc samples per OS.
- **Phases per SHA.** Allow 9 min build, 25 s PostgreSQL readiness, 20 s migration/template and clone, 25 s host and seed, 12 s first API case, 4 s each warm, under 1 s per unit case, 10 s teardown and about 60 s driver overhead. Keep the existing 60 s step guard. Target 27 min build and 5 min driver, 30 min paired, near twice the proxy p95s. The tool couples build and row deadlines, so use 27 min for both under the paired cap. Keep the 5 min driver target visible for CARD-1404. The 38 min wall per invocation includes admission and limits the tool's 45 min per-lease wait. This leaves 8 min for waits at the paired cap, twice the nearby 60 s build and 180 s driver admission p95s.
- **Evidence.** Retain SHA, platform/load, group, roster, TRX, per-test and phase times, slot wait, build and wall time under ignored `.antiphon/checkpoints/<run-id>/`. Separate readiness, seed, clone, host, body and teardown, with bounded DB, HTTP, filesystem, process and other spans. Mark missing phases unknown and show the remainder. Refer any selection, row, batch or run expected or observed over 30 min to Debug with timings and exact run identity.

## Verification design

### Inspection

Read at `f0308c00f6609914d4ec55f21fd6050879e9a4a4`. The five C2609 methods are planned. The four existing methods below each have one unparameterized body. The base has no C2609 methods.

| Bodies read | Boundary |
|---|---|
| `ReviewEndToEndApiTests.GateApproveReview.cs` including both C343 bodies, `DecideAsync`, `NodeAsync` and `ApprovalRecordAsync`. Main partial reset, waits and factory, Overlay, PolicyLayers, ApprovalBar and AskFindings helpers, `AntiphonWebAppFactory`, `TestDbFixture` and `ReviewEndToEndFakes` | V-1, R-1, R-2 use the real API and executor. The record helper hard-codes human-approve. The host keeps bot approvals separately from the listing of people's reviews. |
| `pr-review.yaml`, `ReviewWorkflowPolicy.GatesOff`, `ReviewWalk.Policy`, `ReviewService.DecideAsync`, executor claim, walk and follow, `ReviewWorkflowExecutorStore`, `ReviewWalkStore.ApprovingGateAsync`, `ReviewDecideSteps` route, gate, host pass and approval, `ReviewHostApproval.Decides` | V-1, R-1, R-2. The query restricts run, node, iteration and decision, then picks the latest. It cannot establish execution identity on its own. The CARD-2410 no-push test stops at Queued. |
| `ReviewPollingApiTests` host-approval case and `ProbeStepAsync`, `ReviewGateApprovalReviewTests`, `ReviewGateApprovalReview.PostAsync/UnmetAsync`, `ReviewBranchSteps.MergeAsync` and `ReviewGateSummary.PostAsync` | V-1, V-2, R-1, R-2 distinguish a deciding host review, a bot vote, a status and a refusal comment. Existing helper-only tests stay with rc. |
| `GitHubCodeHostTests` C343 and bot lookup bodies, `Bound`, `Router`, `Host`, `FakeHandler`, `CodeHostRouter.Resolve`, GitHub PR, login, approval, dismissal, requirement and list reads | V-2, R-3 cover credential identity, paging, decision and rules via in-memory HTTP. Other callers of the same lookup remain in rc. |

### Delivery inventory

S1 changes two conditions on an awaited write. There is no new or changed asynchronous transport, enqueue, wake, lease, session input or transcript path.

- A decision commits the gate, completed node and Queued run under the run lock before waking the existing executor. Its DB scan picks up already queued work after a missed wake or a busy pass and can reclaim a stale Running lease. The skip path stays inside the walk. Use the real DB queue and hosted executor for the HTTP cases. Join run ID, iteration, node and gate ID (absent on skip) to repo, PR and reviewed SHA. Wait for the **open MergeGate on that run** before reading the saved output and PR. R-2 also waits for AwaitingMerge after the merge decision. Reject HTTP success, an event, a queued row, a status alone or a timeout as recipient evidence.
- The executor awaits the host lookup and any approval before `FollowAsync` saves the approval record and next node. Read accepted SHA and body under `pr.Read` and reload the node in a fresh scope. R-1 seeds the visible write before save, V-1 re-enters after save and V-2 covers an inconclusive read. These model the two persistence boundaries without killing a worker. They do not test executor scheduling, crash takeover or simultaneous independent runs. No changed queue requires a busy/free/enqueue-failure matrix.
- Substitute the fixture's scripted GitHub, models, reviewer, messaging and refusing runner. V-2 uses the real GitHub adapter with an in-memory HTTP peer. Its zero-write assertions concern suppression. R-1/R-2 require recipient state for successful delivery. No live GitHub or provider receipt is claimed.

### Proves it works now

| ID | Method and layer | Decisive result |
|---|---|---|
| V-1 | `ReviewEndToEndApiTests.C2609_skipped_gate_posts_no_approval` · Integration | The optional gate passed without a decision. Require zero accepted approvals at assertion `skip-votes` (base has one), no approval body, GateReview unset, success at the reviewed head and a saved approval. |
| V-2 | `GitHubCodeHostTests.C2609_incomplete_approval_history` · Unit | A hit at the last possible position wins, a complete short miss returns null and only a full unmatched history raises TooLarge at assertion `full-history` (base returns null). No approval follows that error. |

**V-1.** On PR 26090 use #343's external-contract route, `acme/widgets`, `HeadSha`, no prior vote and one required approval. Create the run with the fixture's default policy admin ops, as in the Overlay partial. Leave out workflowRevisionId. Supply this run overlay and `policyOverrides` containing `gateApprovePostsReview = "review"` and a `gatesOff` dictionary mapping `human-approve` to `["acme/widgets"]`. Keep merge-gate enabled. Check the stamped mode, the yes branch, a succeeded human-approve with outcome approve and the “passed without a person” summary, and no ApprovalGate row. Check `skip-votes` before the unmet warning or GateReview so a real mistaken vote is visible. Require the MergeGate reason for one missing approval, `antiphon/approval` success and `ApprovedSha == HeadSha`.

```yaml
extends: pr-review
set:
  "human-approve.params.optional": true
```

**Distinguish the D-2 predicates within V-1.** After the real skip assertions, use the scoped `ReviewWalk` pattern in `ReviewPollingApiTests.ProbeStepAsync`. Load the parked run, subject and iteration detached. Keep it parked in the DB. First reapply the actual human-approve node reloaded with its saved ApprovedSha. Require no additional approval-status writes, no new vote and identical output. Then use the scoped store and a rolled-back transaction for one synthetic Done gate on that run, node and iteration. Save each changed input so the no-tracking lookup sees it. Supply a fresh succeeded approve execution with `GateOutput` each time. Call `ApplyGateApprovalAsync` directly, outside gate routing. No prior ApprovedSha, bot vote or host note unless stated. Start each variation from a matching ApprovalGate, Approve, lee and unchanged head.

- Vary only the decision to Close, only the output ID to a foreign nonempty GUID, or only DecidedBy to spaces. Require zero PR approvals after each, then no body and no GateReview. With the matching row restored, set its HostApprovalJson to an undismissed approved note for lee, review 93401. Require zero bot votes and status attribution to lee on GitHub with that ID. Leave the execution's opening note absent so the saved decision matters.
- Remove the note. Move only the scripted PR to `FixedHeadSha` for the final fresh call. Restore the scripted head in `finally`. Require no vote on either head and the old-to-new head reason. These internal cases exercise the writer directly and add no TRX results.

**V-2.** Use independent `Host(new FakeHandler(...))` instances with `Bound` (repository 501, PR 42), login review-machine and a head of 40 lowercase b characters. Serve 100 small nonmatching entries per full page, reusing serialized input with fresh responses. Put the sole match (APPROVED, same SHA and login, ID 1000) last on page ten in the hit case. For the short miss send 99 unmatched entries on page ten. For the incomplete case send 100 unmatched entries there. Observe result, exception kind and requested review page numbers separately. Require pages 1 through 10 exactly once in order, page size 100, no page eleven or write. Only catch CodeHostException for the result comparison. Check hit ID and short miss before the incomplete case. A different failure cannot pass.

For the caller, feed the full miss to `ReviewGateApprovalReview.PostAsync` with a fresh adapter, `Router(host)`, logging, review settings and policy set to review. Build a minimal `ReviewWalk` as in `ReviewCompactSummaryWiringTests`, with GitHub subject, `Bound.Repository!.Key` as ProviderRepositoryKey, same PR and head, ApprovalGate and lee. Serve the matching PR read as well. Count review POSTs at the handler and let an unexpected one succeed so a transport error cannot hide it. Require ten review GETs, zero POSTs and a not-posted result carrying the lookup error. No DB or model in this case.

### Guards the regression

For the three new R-1 cases use `StartWithOverridesAsync` with `gateApprovePostsReview = "review"`, non-author lee via `DecideAsync` and unique PRs. Save the open gate ID and compare the Done approval, person and node on the same run after continuation. Require success status on `HeadSha` and the corresponding `ApprovalRecord`. Keep the two existing API cases and both existing adapter cases unchanged. Compare multiline bodies with normalized line endings.

| ID | Method | Decisive observations |
|---|---|---|
| R-1 | `ReviewEndToEndApiTests.C2609_round_limit_approval` | PR 26091 via OpenMinorPr with blocker severity and humanGateAfterBotOnlyRounds set to 1. Require route bot-round-limit and ReviewGate at human-review with “1 bot-only rounds without a human (limit 1)”. After approval require exactly one vote at HeadSha. Its body names lee at the review gate, links this run and contains the escaped recorded reason. Read human-review via NodeAsync and ReviewWalk.Output, require By lee and GateReview posted. |
| R-1 | `ReviewEndToEndApiTests.C2609_existing_bot_approval` | PR 26092 via the #343 external-contract route. While at ApprovalGate seed exactly HeadSha in the PR's Approvals under lock, with no body. Host.Approval populates a different listing. Install a counting ApproveFailure callback returning null. After deciding require zero callback entries, the same singleton, zero new bodies and GateReview “not posted: the bot already approved bbbbbbb”. |
| R-1 | `ReviewEndToEndApiTests.C2609_review_forbidden` | PR 26093 on that route, one required approval. Have ApproveFailure count and return Rejected, HTTP 403 with a distinct message. Require one attempt, zero approvals or bodies, GateReview “not posted: ” plus that message, intact approval and the unmet count and PR URL in both merge gate reasons and saved warnings before Merge. |
| R-2 | `ReviewEndToEndApiTests.C343_a_gate_approve_posts_one_approving_review_naming_the_person_so_a_protected_branch_merges` | With review enabled require one vote at HeadSha, one attributed body with reason and link, posted record, no unmet reason and one rebase merge at that head. |
| R-2 | `ReviewEndToEndApiTests.C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained` | Default gives zero votes and GateReview unset. Require unmet reason and warning before Merge, zero merges, the 405 detail and remedy on the run and explanation in the last PR reply. |
| R-3 | `GitHubCodeHostTests.C343_the_review_requirement_reads_the_review_decision_and_the_largest_required_approval_count` | Ruleset survives a protection 403 with two required, owner needed, unsatisfied and correct URL. Readable protection gives three and satisfied. Absent requirements give null. |
| R-3 | `GitHubCodeHostTests.The_bots_approval_at_the_head_is_found_and_others_are_not` | Skip wrong login, COMMENTED and wrong SHA before returning mixed-case bot review 4 with its URL. Another head misses. |

### Guard inventory

| Guard | Plan and evidence | Safety-critical invariant | Control |
|---|---|---|---|
| G-1 | V-1 · D-2 | An absent deciding gate cannot authorize a vote. | PC-1 |
| G-2 | V-1 · D-2 | Only an Approve row qualifies. | PC-2 |
| G-3 | V-1 · D-2 | The recorded gate must belong to this execution. | PC-3 |
| G-4 | V-1 · D-2 | The recorded decider must be nonblank. | PC-4 |
| G-5 | V-1 · D-2 | A deciding host review owns attribution and excludes a bot vote. | PC-5 |
| G-6 | V-1 · D-2 | Skipping preserves the success status and approved head. | PC-6 |
| G-7 | V-1 · Retry | A saved ApprovedSha ends replay before writes. | PC-7 |
| G-8 | V-1 · Retry | A later head change forbids the vote. | PC-8 |
| G-9 | R-1 · D-2 | A person's review-gate vote carries the recorded reason. | PC-9 |
| G-10 | R-1 · Retry | A visible approval before save prevents a second POST. | PC-10 |
| G-11 | R-1 · Retry | A denied write preserves the decision and records refusal. | PC-11 |
| G-12 | R-2 · D-1 | Only opt-in authorizes a post. | PC-12 |
| G-13 | R-2 · D-1/D-2 | One approving review lands at the reviewed SHA. | PC-13 |
| G-14 | R-2 · D-1 | An unmet rule is visible before Merge. | PC-14 |
| G-15 | R-2 · D-1 | A refused merge reaches the run and PR with the explanation. | PC-15 |
| G-16 | R-3 · D-3 | Only the posting login matches. | PC-16 |
| G-17 | R-3 · D-3 | Only APPROVED matches. | PC-17 |
| G-18 | R-3 · D-3 | A different commit cannot supply the vote. | PC-18 |
| G-19 | V-2 · D-3 | Scan the last allowed page before declaring uncertainty. | PC-19 |
| G-20 | V-2 · D-3 | A short final page proves absence. | PC-20 |
| G-21 | V-2 · D-3 | A full, unmatched page at the cap fails closed. | PC-21 |
| G-22 | V-2 · D-3 | A failed lookup never permits a fresh write. | PC-22 |
| G-23 | R-3 · D-1 | Denied protection reads preserve the known rule. | PC-23 |

### Positive controls

**23 guards, 23 mapped, 0 missing, 0 duplicate PC maps. All pending.** One compiling variant per guard. The first word in the variant cell names it. Each exact filter selects a single unparameterized method in `tests/Antiphon.Tests`. Use the indicated Shouldly messages for new assertions. Check each listed count before dependent body, record and warning assertions. In the adapter identity test the tuple comparison follows the non-null check.

The [static coverage reader](../../testing-and-build.md#static-plan-to-test-coverage-card-08910901) flags unlabeled predecessors in both existing C343 API cases (PC-12 and PC-13). They check creation (201 in StartRunAsync) and decision (200 in DecideAsync). Both must still succeed. The variants affect only the later executor write. Keep the existing checks and reject failures there. Give new assertions stable, distinct messages so earlier checks can be distinguished from the intended failure.

| PC | Production defect and reachability | Detecting filter | First decisive red |
|---|---|---|---|
| PC-1 | Skip. In ApplyGateApprovalAsync also call PostAsync as ApprovalGate when gate is null. The skipped edge still has review enabled and the PR is eligible. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `skip-votes` count 0 → 1. |
| PC-2 | Decision. Drop the Approve restriction in ReviewWalkStore.ApprovingGateAsync. The sole Close row otherwise matches even the output ID. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `closed-votes` count 0 → 1. |
| PC-3 | ID. Omit only the GateId equality in ApplyGateApprovalAsync. The named approval still matches run, iteration and node. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `foreign-votes` count 0 → 1. |
| PC-4 | Person. Accept any non-null DecidedBy. The spaces case passes ID and host checks. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `blank-votes` count 0 → 1. |
| PC-5 | Host. Remove only the hostApproval exclusion on posting. The stored note decides the matching named gate. No bot vote exists. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `host-votes` count 0 → 1. |
| PC-6 | Status. For a missing gate in ApplyGateApprovalAsync send Pending in place of Success. The skipped walk still follows approve. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `skip-status` Success → Pending. |
| PC-7 | Saved. Remove the early return in ApplyGateApprovalAsync. Re-enter with the completed output. The original success is already visible. Status precedes any duplicate check. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `replay-status-delta` 0 → 1. |
| PC-8 | Move. Remove PostAsync's head mismatch return. The last fresh call has matching approval evidence, a moved PR and no prior vote. | `/*/*/ReviewEndToEndApiTests/C2609_skipped_gate_posts_no_approval` | `moved-votes` count 0 → 1. |
| PC-9 | Reason. Pass an empty reasons list to PostAsync. The unchanged head, blocker, limit one and recorded lee decision still reach the review gate write. | `/*/*/ReviewEndToEndApiTests/C2609_round_limit_approval` | `limit-reason` body contains the escaped limit reason → missing. |
| PC-10 | Reuse. Remove the existing-review return in PostAsync. The seed is visible but no approval record has yet been saved. | `/*/*/ReviewEndToEndApiTests/C2609_existing_bot_approval` | `reuse-attempts` new attempts 0 → 1. |
| PC-11 | Denied. Return posted from the PostAsync catch on 403. One attempted vote is refused on the opt-in path. | `/*/*/ReviewEndToEndApiTests/C2609_review_forbidden` | `refused-result` not posted with the specific 403 → posted. |
| PC-12 | Default. In ReviewGateApprovalReview.Mode default null to Review. The unconfigured protected PR has a real decision and no vote. | `/*/*/ReviewEndToEndApiTests/C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained` | `none posts no review` count 0 → 1. |
| PC-13 | Head. Supply walk.Run.Subject.BaseSha to ApproveAsync in PostAsync. The head check still sees the unchanged PR and the base differs. | `/*/*/ReviewEndToEndApiTests/C343_a_gate_approve_posts_one_approving_review_naming_the_person_so_a_protected_branch_merges` | `one approving review, at the reviewed head` singleton HeadSha → BaseSha. |
| PC-14 | Warn. Leave the run warning but omit adding unmet to reasons in GateAsync. The branch needs one and default posts none. | `/*/*/ReviewEndToEndApiTests/C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained` | Open MergeGate reasons lose the required-count and PR-link prefix. |
| PC-15 | Refusal. In NeedsApprovingReviewAsync send a generic nonempty refusal comment instead. The 405 and run warning still reach the continuation. | `/*/*/ReviewEndToEndApiTests/C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained` | Last conversation reply loses the approving-review explanation prefix. |
| PC-16 | Login. Drop login equality in FindApprovalAsync. The first row is an approval at the right SHA by dana. | `/*/*/GitHubCodeHostTests/The_bots_approval_at_the_head_is_found_and_others_are_not` | Review ID and URL tuple selects ID 1 instead of 4. |
| PC-17 | State. Drop the state check. The login still excludes row 1. Row 2 is COMMENTED on the requested head. | `/*/*/GitHubCodeHostTests/The_bots_approval_at_the_head_is_found_and_others_are_not` | Review ID and URL tuple selects ID 2 instead of 4. |
| PC-18 | Commit. Drop commit equality. Login and state exclude the first two entries, row 3 has another SHA. | `/*/*/GitHubCodeHostTests/The_bots_approval_at_the_head_is_found_and_others_are_not` | Review ID and URL tuple selects ID 3 instead of 4. |
| PC-19 | Last. Throw TooLarge before scanning a full page ten. All nine earlier pages miss. | `/*/*/GitHubCodeHostTests/C2609_incomplete_approval_history` | `last-hit` ID 1000 → TooLarge. |
| PC-20 | Short. Make the short-page condition length less than PageSize minus one. Page ten has exactly 99 misses. | `/*/*/GitHubCodeHostTests/C2609_incomplete_approval_history` | `short-miss` null without error → TooLarge. |
| PC-21 | Cap. Return null instead of throwing after the tenth full miss. Both the hit and short cases still pass. | `/*/*/GitHubCodeHostTests/C2609_incomplete_approval_history` | `full-history` TooLarge → null without error. |
| PC-22 | Unknown. In PostAsync's catch on TooLarge, also await ApproveAsync with the bound target, reviewed head and a body. The direct lookup still throws and the caller's fake accepts writes. | `/*/*/GitHubCodeHostTests/C2609_incomplete_approval_history` | `unknown-posts` count 0 → 1. |
| PC-23 | Rules. Reset the count in the protection-read catch in GetReviewRequirementAsync. The prior ruleset supplied two and reviewDecision is REVIEW_REQUIRED. | `/*/*/GitHubCodeHostTests/C343_the_review_requirement_reads_the_review_decision_and_the_largest_required_approval_count` | First requirement equality changes count 2 → 0 with the owner rule intact. |

**Classification for every variant** is `higher-tier-required` (`binding-missing`), **binding required after Code**. Code runs only ordinary V/R. Review judges the design and ordinary evidence. No mutation pass here, in Code or in Review. Only for a separately commissioned post-land Mutation, bind every variant to verified O/L under the [mechanical contract](../../mechanical-pc-contract.md). Pin symbols, unique compiling replacements, allowed files, hashes, tool arguments, case and first assertion at L. Keep tests fixed.

Run all bound PCs individually with fresh evidence per phase, forced rebuild and loaded-output proof. Baseline and restored each require exit 0, one executed, one passed. After the break require exit 1, one executed, zero passed and just the indicated failure. No skips, extra results, fixture errors or stale outputs. Restore exact bytes from the external backup even on failure, check preimage, HEAD and index, then prove green on the same filter.

### Out of scope

- No new transport, deployment, switch, UI, schema, bot routing or approval replay. Live vote eligibility, code-owner satisfaction and independent simultaneous writers remain outside this fixture. A scripted merge proves Antiphon's handling of the specified rule.
- API permissions, competing decisions and held-push 409, unsupported hosts, missing PRs, dry runs, mandatory status failures, dismissal, watch and failed PR-comment recovery retain their existing behavior. Their unchanged entry guards are outside the two S1 edits. Wider caller suites stay with rc.

### Existing tests affected

Only `ReviewEndToEndApiTests` and `GitHubCodeHostTests` gain methods. Keep all four existing R-2/R-3 bodies in both checkpoints. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) on the four S1 paths returns 36 classes, including `C1729LayeringGuardTests`, `TestFixtureCleanupGuardTests`, `TestLaneCategoryGuardTests` and 33 derived readers. Leave the wider selection to rc. No migration or downgrade, public DTO or route, operation label, remote script function, statement budget or Windows-only match. Keep `ReviewGateApprovalReviewTests`, `ReviewBotRoundLimitGateHoldTests`, `ReviewPollingApiTests` and unrelated partials with rc.

### Cost

- **Code floor 60 min** across the two exact filters below, 30 + 30. Expected elapsed work is **24 min** before admission, two 9 min builds and two 3 min setup, test and teardown periods. One combined driver per SHA saves about **2 min** against the original four rows (two separate 1 min unit launches). Both classes use the same project, properties and OS. Changed source requires a distinct build.
- **Mutation floor 809 min**, conditional estimate only. PC-1 through PC-15 cost 12 min per phase (9 build + 3 integration). PC-16 through PC-23 cost 10 per phase (9 + 1 unit). Budget 260 baseline + 260 red + 23 edit/restore checks + 260 restored green + 6 discovery/reporting. Each phase is its own foreground invocation. **Combined floors 869 min**, expected work 833 min excluding authoring, binding and slot waits. No PC time is charged to ordinary Code.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams).** Each of the nine cases starts 0/0/0 children in setup/product/teardown on Linux and Windows (0 s Windows launch tax at 0.6 s/start). Charge the launcher, executor, build, discovery and test host once per row. Reuse one PostgreSQL template, isolated clone and guarded in-process factory per invocation. Keep ReviewEndToEnd serial for shared settings and fakes, reset caches and scripts, use distinct PRs and restore overrides in finally. Unit cases can overlap with private handlers and caches. No CLI contract, limiter change, added sleeps or new product deadlines. Use the existing bounded run-state waits and await direct calls.
- Seed one vote or gate directly. Use one iteration and at most one blocking finding. Reuse each saved observation until state changes. Page probes are linear with fixed 100-entry pages and a ten-page bound. Doubling the history beyond the cap adds no reads. Compare outcomes and identities, independent of host speed or command text. No missing seam or budget.

### Checkpoints

Server, Any OS, default placement. One isolated build and one canonical TUnit filter per pushed SHA. The [combined filter](../../testing-and-build.md#combined-class-filters-card-0403) covers only the two named classes. The base has two C343 methods in the API partials, one C343 method in the adapter and one matching bot lookup. Require **exactly the nine distinct methods** in the V/R tables in each fresh TRX, six Integration and three Unit. Each runs once. Min is the execution floor, independent of internal variants.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2609-red/` | approval-red | `/*/Antiphon.Tests.Review/(ReviewEndToEndApiTests*)|(GitHubCodeHostTests*)/(C2609_*)|(C343_*)|(The_bots_approval_at_the_head_is_found_and_others_are_not*)` | V-1, V-2, R-1, R-2, R-3 | 9 executed, only V-1 and V-2 fail as specified, 7 passed, 0 skipped | 9 | 30 |
| CP-2 | S1-green | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2609-green/` | approval-green | `/*/Antiphon.Tests.Review/(ReviewEndToEndApiTests*)|(GitHubCodeHostTests*)/(C2609_*)|(C343_*)|(The_bots_approval_at_the_head_is_found_and_others_are_not*)` | V-1, V-2, R-1, R-2, R-3 | 9 executed, 9 passed, 0 failed or skipped | 9 | 30 |

totalTimeoutMinutes: 30
totalTimeoutOverrideReason: CARD-2609 runs one SHA at a time. Each row already allows about twice the 924 s paired p95. Doubling that allowance again gives 70 min per selected row or 130 min for the unused union.

Commit and push the two test files before CP-1. Only exit 1 with the two specified assertion failures counts as red. After that receipt implement D-2 and D-3 together, commit and push, then run CP-2 for exit 0. Use the corresponding command at each clean HEAD and keep source frozen through completion.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-18-card-2609-approve-review-plan.md --after S1-red --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 27m --hard-wall-timeout 38m --max-wait 570s
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-18-card-2609-approve-review-plan.md --after S1-green --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 27m --hard-wall-timeout 38m --max-wait 570s
```

The runner takes the slots. The importer warns about the lower total and accepts the explicit reason. The 27 min override replaces the importer's 90 min advisory deadline. On 75 repeat `scripts/antiphon checkpoints wait --run <run-id> --max-wait 570s` until terminal. Report 4 as unrun. Preserve each unedited CHECKPOINT line, waits, actual commit, verified build source, failures and TRX path. Reject zero, extra, skipped or missing cases and setup failures. Keep red evidence separate from green. Code and Review run `scripts/antiphon evidence-diff --base <recorded-Code-base> --head <pushed-Code-SHA>`.
