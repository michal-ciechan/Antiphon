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

### Checkpoints

Server lane, Any OS, live defaults. Both runner routes were checked. Bind each group to its committed HEAD with `--expected-source-sha`. Require exact fresh TRX names and zero skips. The base has no `C2609_` matches, two `C343_` methods in the API class, one in the host class and one matching bot lookup. Only V-1 and V-2 should fail on red at the stated assertions.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2609-red/` | gate-red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(C2609_*)\|(C343_*)` | V-1, R-1, R-2 | 1 specified failure, 5 passed | 6 | 12 |
| CP-2 | S1-red | CP-1 | lookup-red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/(C2609_*)\|(C343_*)\|(The_bots_approval_at_the_head_is_found_and_others_are_not*)` | V-2, R-3 | 1 specified failure, 2 passed | 3 | 1 |
| CP-3 | S1-green | `tests/Antiphon.Tests -> bin-c2609-green/` | gate-green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(C2609_*)\|(C343_*)` | V-1, R-1, R-2 | 6 passed, 0 failed | 6 | 12 |
| CP-4 | S1-green | CP-3 | lookup-green | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/(C2609_*)\|(C343_*)\|(The_bots_approval_at_the_head_is_found_and_others_are_not*)` | V-2, R-3 | 3 passed, 0 failed | 3 | 1 |

## Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) against [the table](../../../tests/impacted-classes.json) for S1 selects layering, fixture cleanup and lane category guards plus derived readers. No Windows-only rows, migration, public DTO or route, operation label, remote script or statement budget changes. Leave those guards, `ReviewGateApprovalReviewTests`, `ReviewBotRoundLimitGateHoldTests`, host approval, dry-run and watch suites to rc.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). `Antiphon.Tests` references Server, which consumes the linked Review sources over Core and Persistence. No dependency change. Budget 13 min per source group, 26 min serial before admission.

- **Integration, CP-1/3.** One 9 min build. Allow 25 s PostgreSQL readiness, 20 s migration/template and clone, 25 s host and seed, 12 s first case and 4 s each warm, 10 s teardown and about 60 s driver overhead. Share the guarded factory and DB setup once per run. Keep serial reset, distinct PRs, restored settings and the existing 60 s step guard.
- **Unit, CP-2/4.** Reuse the build. Allow about 55 s startup/discovery, under 1 s per case and 2 s teardown. In-memory responses only. No database or server startup. Both lanes use scripted dependencies and bounded waits, no live GitHub, model, runner or per-test child processes on either OS. Charge launchers and test hosts per row. No new deadline or sleep.
- **Calibration.** [CARD-2601](2026-12-18-card-2601-plan.md#performance-budget) measured 21 nearby Linux integration rows on 24 cores at load 4.3–61.8, p95 build 804 s and driver 140 s, paired 924 s at `2a4ae92ec28e5759b9a22cfb2edb71e83a8ad24c`. [CARD-2225](2026-12-12-card-2225-remainder-plan.md#cost) reports two driver samples each for this integration class and a same-project neighbour, p95 142 s and 66 s. Target about 2× p95 with 27 min build, 5 min integration driver (30 min combined) and 135 s unit. TestDesign should refine the shared tool limits. Bound slot admission separately at 45 min per lease. Exact selections and Windows are provisional under CARD-2609/CARD-1404. Recalibrate from red, green and the next three comparable rc samples per OS.
- Keep SHA, platform/load, roster, TRX, per-test and phase times, slot wait, build and wall time under ignored `.antiphon/checkpoints/<run-id>/`. Separate database, HTTP, filesystem, process and other spans. Mark missing phases unknown. Any selection, row, batch or run expected or observed over 30 min requires Debug with timings.
