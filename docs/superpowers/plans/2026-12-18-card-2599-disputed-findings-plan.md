# CARD-2599 · Finish the disputed findings gate

**Keep the #336 implementation.** All four acceptance examples have direct witnesses on master. Three gaps remain in the expected behaviour. A summary can still dispute the wrong finding, a fix can leave its gate waiting, and the panel can describe a different action from the one it submits. Each has a single-writer reproduction below.

Source reviewed on `a91cae3ec3003278080ebb34caf910f8dce09959` and checked against fetched `origin/master` at `9e4996ee8e2c7fc22e9681c70e0bc5f1ddb09541`. The relevant change is `42078adf75abfa1f5e65b5338db645534e0872ed` (GitHub #336). The later CARD-2571 integration `f25a4517b0b6fd120fce036dd5521c6031e9c066` preserved resolver identity and added the manual fix path. CARD-2597 limits host approval to review and approval gates. CARD-2604 changes reviewer cost accounting. CARD-2579 changes pack and summary coverage. Leave all three intact. This assessment is from source and existing test bodies. It makes no deployment or test-pass claim.

## Ground truth

| Card assumption or expectation | What master does | Disposition |
|---|---|---|
| The page dismisses F5 but the gate waits for a new escalation. | `ReviewService.RespondAsync`, `RespondFromAskAsync`, the accept/wontfix command and `RespondBatchAsync` reconcile transitions before save. `SettleDisputesAsync` also reconciles after sync even with no pending adjudication. `ReviewDisputes.Reconcile` retains each reason with status, actor and time and appends `superseded: every disputed finding on it was settled` to both reason representations on last settlement. | Keep. `ReviewPollingApiTests.DisputedGate.cs` has the GH336 page-dismiss case. The settlement unit class covers partial and last settlement. The page has no separate Accept or Reopen action in `ReviewService.Apply`. No new verbs are needed. |
| A resolved F10 lacks a finding event. | `GitHubCodeHost` reads `resolvedBy.login`. `ReviewThreadSync.FollowState` writes a non-posting state event when status changes, including resolution and reopening. The blocker exception remains. Sync passes the tracked findings to reconciliation. | Keep the GH336 resolution API case, `ReviewThreadRulesTests` and resolver, repeat and unknown-actor unit coverage. |
| One decision and ambiguous labels cover all findings. | `GateDecisionRequest.Findings`, `DecideDisputedFindingsAsync`, `GatePanel` and `gateRules.ts` already support opposite choices, a default, explicit author/review/undecided copy and attribution. GH336 tests exercise the API and UI. | Keep the wire shape and wording. Align decisions with the outstanding reasons and final choices in S2–S3. |
| A summary disputes F5 just because the review lists it. | `ReviewConversationReplies.Take → BindItems` drops a quoted review header and body. `ReviewDisputedGateSettlementTests` covers the general reply and a summary with **two** named keys. But `Items` returns the entire statement when `BindText` finds fewer than two keys or an ambiguous match. Its key-first search also masks a different item's title or location. | S1. With intent classification off, `The cache policy is by design` followed by `F4 fixed in abc1234` in the same paragraph can dispute F4. `ReviewThreadSync.Classify` checks dispute words first. |
| Every fix that ends a dispute settles the gate. | `ReviewRoundsPolicy.OpenStatuses` includes Disputed. `CheckFixesCoreAsync` saves the verifier's changes without a gate update. `ReconcileAsync` syncs **before** `FinishCheckAsync` changes status. A recheck from the `await-fixes` wait can enter the walk with the gate still open. A normal moved-head refresh already calls `SupersedeGatesAsync`. | S2. The manual request can be the last operation on an unpolled PR. A future sync is not assured. Preserve supersession on push, close and merge. |
| The panel shows the current status and the decision being made. | `GateFindingKeys` includes settled history. The server loops over every listed finding currently Disputed even if its old reason is settled. The panel excludes those reasons, prefers the saved settlement phrase over the live status, and gives the last bulk choice precedence over uniform row overrides. | S2–S3. A new dispute can receive an invisible default, a reopened thread can read as still accepted, and the button can say dismiss while every row says keep open. |

## Decisions

**D-1 · Bind the answer one item at a time.** In the existing `Items` loop split lines, sentences and semicolon clauses before applying key, title and location precedence. Drop the unbound lead-in. Attach unnamed continuation text to its preceding item. Keep one joint assertion such as `F2 and F3 are fixed` bound to both. An explicit item label such as `- **F7**:` owns its text even when it cross-references F4. Keep successive clauses for the same target together and preserve the existing one imported reply per source ID and finding. Remove the whole-paragraph fallbacks that put unrelated text back. Preserve single-finding quotes, command exclusion, authorship, age checks, ambiguity mapping and replay markers. A classifier change would still feed the wrong text to both the model and the event history.

**D-2 · Make a file reference specific.** Retain whole keys, exact titles of at least 16 characters and exact repository-relative `path:line` from [CARD-2412](2026-12-10-card-2412-summary-reply-plan.md). For an answer item with no stronger match, accept a whole repository-relative file path alone only when it identifies one eligible finding. A shared path, basename fragment, longer path or mismatched explicit line gives no file-only match. This implements the card's “file” without guessing which of several findings in one file was meant. Keep this fallback in answer-item matching. A file in quoted context or the separate on-demand fix-claim reader must not acquire new authority. Avoid a new model call or heuristic topic matching.

**D-3 · Settle a verified change in the save that owns it.** Keep `ReviewDisputes` as the only owner of reason updates and last-item closure. Before each checking batch, retain references to its currently Disputed inputs. After the batch, project only those that actually left Disputed into their matching unsettled reasons. Use the checker identity `ReviewWalk.BotLogin`, resulting lower-case status and finding's `UpdatedAt`. A missing-file verdict can have no event, and the previous escalation event is the wrong time. Never attribute a bot verdict to the person who requested the check.

Share the existing reconciliation loop and close logic between the full-set and checked-subset paths. The full-set path keeps its existing `removed` semantics. On the checked subset, an absent key means **leave that reason alone**. A filtered walk query cannot establish removal. Use a keyed lookup for the changes. Skip storage work for an empty change set. Use the tracked open dispute gate from `run.Gates` when present, including a gate just added during the same sync. Otherwise use the existing scoped `IReviewServiceStore.OpenDisputedFindingsGateTrackedAsync` once per changed batch. `ReviewRunGraph.Walk` does not eagerly load gates. The mapped relationship in `ReviewEngineModel.cs` connects an added gate to its tracked run. No second findings query, per-finding save, global EF interceptor, background sweep, new lock or extra sync. Removing this local batch helper would duplicate the partial-set and actor rules across manual, reconcile and workflow writers.

**D-4 · Decide only the escalation still waiting.** Validate request keys against the gate's full listed set as today. For action, intersect its **unsettled** disputed-finding reasons with live Disputed rows. Apply both explicit choices and the default only to this set. A dismissed F1 disputed again from its page while F2 waits must be adjudicated afresh. The old F1 reason cannot authorize a decision on the new dispute. `ListOnGate` already replaces that reason on fresh escalation. Preserve old outcomes, unknown-key refusal, existing permissions, blocker handling, learn signals and the gate-wide default for older clients. No new decision endpoint, stored state or generation counter.

**D-5 · Distinguish the live finding from the recorded decision.** Keep the historical actor, timestamp and outcome. Show the current status alongside a settlement when it has since changed. Use final choices of waiting rows to derive the uniform submit label, request default and success notice. For mixed choices keep the existing per-finding label and explicit map. On completed gates use the recorded per-finding outcomes for the label when available, falling back to the legacy decision. Reserve the “every finding” message for the exact all-settled reason. A push can supersede a gate while its findings are still disputed. No independent client adjudication or change to other gate kinds.

## Implementation slices and red-first witnesses

Each slice has a test-only commit against the old behaviour, then its fix. Push each before the corresponding checkpoint. TestDesign supplies detailed assertions, controls and the executable manifest. Keep the existing #336 cases unchanged.

### S1 · Summary replies

Edit `server/Application/Review/ReviewConversationReplies.cs` for D-1 and D-2 and clarify the item and file rules in [section 7.7](../../features/012-review-engine/getting-started.md#77-disputed-findings-how-a-pr-author-accepts-or-disputes-a-finding-github-228). Add three unit methods in `tests/Antiphon.Server.Review.Tests/Review/ReviewDisputedGateSettlementTests.cs`.

| Method | Red on master and required result |
|---|---|
| `C2599_general_lead_in_cannot_dispute_the_only_named_item` | Through `ApplyAsync` with the existing `BodyQuote`, a trusted submitted review and intent off, use “The cache policy is by design. F4 fixed in abc1234.” Today F4 gets Dispute. Expect only its own clause, a Fixed reply and WillFix. F5 has no event or signal. Replay adds nothing. |
| `C2599_each_item_uses_its_own_key_title_or_location` | One comment has an F4 label, a distinct long title and a distinct exact location in separate clauses. Today the key absorbs all three. Assert three separate bindings and texts. Use titles without embedded keys and different paths or lines. Retain joint-key and single-quote controls. |
| `C2599_only_a_unique_whole_file_names_a_finding` | A backticked unique `src/Imports.cs` in an unquoted answer binds F5. Today it binds nothing. Also check shared, suffix, wrong-line and quoted-only paths give no new binding. |

### S2 · Dispute settlement and decision scope

In `server/Application/Review/ReviewDisputes.cs` implement D-3 and expose the unsettled key selection for D-4. In `ReviewService.cs` use that selection in `DecideDisputedFindingsAsync`. Keep the response and ordinary sync paths on their existing full-set reconciliation. Apply D-3 at the following boundaries under the same application directory.

| File and batch | Where the result belongs |
|---|---|
| `ReviewService.FixCheck.cs` · `CheckFixesCoreAsync` | Both POST fix-check and the command. Apply after stale-result checks and repeat suppression, before the existing save in the transaction. Keep summary delivery after commit. |
| `ReviewService.cs` · `FinishCheckAsync` for `ReconcileNode` | Capture after sync, reconcile after verifier, anchor and model verdicts before the claimed save. A newly added gate must be handled in memory. Leave terminal refresh supersession alone. |
| `Execution/ReviewFixVerifySteps.cs` · `FixVerifyAsync` and `ApplyReviewerRowsAsync`, `Execution/ReviewIntakeSteps.cs` · `DeltaAsync`, `Execution/ReviewThreadVerdictSteps.cs` · `ThreadVerdictsAsync` | Pass the tracked inputs through the same small helper around each status-changing batch. Use the walk's existing service scope for the gate lookup only on a real exit. Delta is the fallback when FixVerify is absent or off. Thread verdicts concern imported findings only. Keep the walk's existing guarded save and publish. |

Clarify [API dispute timing](../../features/012-review-engine/api.md) and the [manual check description](../../features/012-review-engine/getting-started.md#check-fixes-on-demand-github-320) including the method comment. The round, head, workflow gates and budgets stay put. A dispute queue item follows the verdict. No model, host write, approval rule or summary retry changes.

Add four methods to `tests/Antiphon.Tests/Review/ReviewPollingApiTests.DisputedGate.cs`. Reuse `DisputableRunAsync`, `DisputeThread`, `DisputedGateAsync`, the scripted fixes from `ReviewPollingApiTests.FixCheck.cs` and the GH336 two-finding setup. Verify the finding transition first and then read the **same gate ID** in a fresh request before another poll. Check last settlement has Done, null decision, the exact supersession reason once, the settled status, actor and time. Today those saves leave the gate open or apply a choice to the wrong dispute.

| Method | Trigger and distinguishing assertion |
|---|---|
| `C2599_manual_fix_settles_the_gate_in_the_same_request` | On an already escalated F1, run a same-head manual not-fixed verdict then a confirmed fix. The first keeps the reason waiting. The second must yield Fixed and close the gate without an iteration or follow-up sync. |
| `C2599_reconcile_settles_a_gate_opened_in_its_own_sync` | Supply the disputed thread immediately before POST reconcile on the same live head. Enable file reads and `MissingFilesReadAsNull` with no entry for the finding's file. The anchor rule sets Outdated after sync opened the gate. Require settlement on that added gate. |
| `C2599_wait_recheck_settles_the_original_dispute` | While awaiting fixes, advance the scripted PR with `FixDiff` and take the wait's POST rounds recheck edge before a moved-head refresh. Script a confirmed fix. Await the persisted second iteration's fix result, then check the original gate closed for settlement. A push supersession is not evidence. |
| `C2599_old_gate_default_skips_a_new_dispute` | Dismiss F1 on a two-item gate and dispute it again via responses without a sync. Send `decision = Approve` with only F2 overridden to AnotherRound. Today F1 is dismissed again. Require F1 still Disputed, its old settlement unchanged and no new decision event on F1. F2 alone becomes Open. |

### S3 · What the person sees

Apply D-5 in `client/src/features/review/run/GatePanel.tsx`. Mirror D-4 in `client/src/features/review/fake/fakeReviewApi.ts`, preserving the text-only demo gate fallback only where no typed reasons exist. Reuse the current copy and status formatting. Add two cases in `client/src/features/review/run/GatePanel.disputes.test.tsx`.

- `C2599_uniform_overrides_replace_the_bulk_choice` selects Dismiss for all, then Keep open separately on each row. Today the button still says dismiss. Check the button, MSW payload default and both overrides agree on AnotherRound. Check an already-decided response whose uniform recorded outcomes override an older default.
- `C2599_live_status_preserves_settlement_history` shows an accepted-by-Lee reason, a now-open finding and a second dispute. Today only the old status is visible on the first row. Require both the current status and the earlier actor, with choices only for the second row. Rerender as superseded by a push and check the heading makes no claim that every finding settled.

## Existing tests affected

The [CARD-1782 table](../../../tests/impacted-classes.json) and [lookup](../../testing-and-build.md#impacted-classes-card-1782) for the proposed files select `layering-guard` → `C1729LayeringGuardTests`, `test-fixture-cleanup` → `TestFixtureCleanupGuardTests` and `test-lane-category` → `TestLaneCategoryGuardTests`. No migration, public DTO or route shape, operation label, remote script function or statement budget changes. Keep existing `ReviewConversationRepliesTests`, `ReviewReplyDeferralTests`, `ReviewReviewerRowsTests`, `ReviewEndToEndApiTests`, workflow and guard coverage with rc. The plan itself changes documentation only.

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). Both TUnit projects reference Server, which consumes the linked Review application sources. The client uses the existing contract. No project split or additional setup is justified. Each row below runs once red and once green on different committed sources. One project build per source group. All lanes are **Any OS**, using live placement defaults. Both runner routes were checked. No host or platform pin.

| Slice and exact selection for TestDesign | Expected work per run excluding admission | Execution target |
|---|---|---|
| S1 · Unit · `tests/Antiphon.Server.Review.Tests` · `/*/Antiphon.Tests.Review/ReviewDisputedGateSettlementTests/*` | 11 results, 8 existing and 3 new. Build ~288 s, driver ~26 s including startup 7 s, private in-memory data and bodies under 0.25 s each, teardown 1 s. Allow 6 min. | 10 min build, 51 s driver, 11 min combined. |
| S2 · Integration · `tests/Antiphon.Tests` · `/*/Antiphon.Tests.Review/ReviewPollingApiTests/(C2599_*)\|(GH336_*)` | 7 results, 3 existing and 4 new. Build ~600 s, PostgreSQL start/readiness 30 s, migrations/template and clone 20 s, host and seed 15 s, bodies ~5 s each with up to 15 s for recheck, teardown 10 s. Allow 12 min. | Provisional 20 min build/row override. Retain the fixture's 60 s step guard. |
| S3 · Vitest · `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review src/features/review/run/GatePanel.disputes.test.tsx` | 8 cases, 6 existing and 2 new. Up to 90 s cold dependency setup, 120 s typecheck/lint, 25 s startup, ~1 s per case, 3 s cleanup. About 2.5 min warm or 4 min cold. | Provisional 5 min warm, 8 min cold. Retain 20 s Vitest case limit. |

No `C2599_` collisions and exactly three `GH336_` methods in that partial class at inspection. Check fresh executed names and counts on both trees. Only the new cases should fail at their named behaviours on red. No fixture errors, skips, zero discovery or timeout as proof. Independent runs total about 44 min serial across six commits before waits. Keep each run separate. Use the checkpoint runner's committed HEAD binding, isolated output per build, and explicit row overrides near the targets. Record the shared build/driver ceiling where the tool cannot separate them. Keep derived totals, 45 min admission ceiling per acquisition and independent wall cap. Exit 4 means unrun.

- **Evidence basis.** [CARD-2604](2026-12-17-card-2604-plan.md#performance-budget) measured 17 green single-class Review rows, paired p95 312.5 s on Debian 12, 24 cores, analyzers off, including run `20261216-121811-a3a3`, SHA `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`, load 39.52. CARD-2579 at the fetched master extended this to 69 small rows, load 4.27–61.81, p95 build 288.47 s, driver 25.43 s, paired 312.48 s. The [CARD-2597 polling and client proxies](2026-12-17-card-2597-github-gate-approvals-plan.md#performance-budget) include two polling runs of 548 and 598 s including build, host load unknown. No measured p95 for these exact selections or Windows. Estimates are provisional under CARD-2599 and CARD-1404. Collect red, green and the first three comparable rc observations per OS, then tune to about twice measured p95 without extra runs.
- **Isolation.** Share the integration class factory, guarded host and migrated database template once per run. Keep the existing serial fixture reset, unique PR and thread IDs, and restore mutable fake capabilities and files in cleanup. Use scripted decisions, code host and MSW. No live GitHub, model, broker or runner. Unit and client cases need no server, container, migrations or clone. Fixed timestamps and the existing bounded completion signals suffice. No sleep or product deadline change. Zero per-case child starts in setup, product and teardown on Linux and Windows. Charge the build, test host, client launcher, Node workers and any database bootstrap once per run.
- **Recording.** Preserve TRX or Vitest output, exact roster, SHA, platform, load, slot waits, builds, phase and case durations under ignored `.antiphon/checkpoints/<run-id>/` and the client log in `logs/client-tests.log`. Separate DB, HTTP, process, filesystem and other spans from wall time. Mark unavailable phases unknown. Any selection, batch or run expected or observed over 30 min goes to Debug with its timings.

## Limits and handoff

Existing stale gates can heal on the next normal sync. Do not backfill old reasons or reclassify stored replies. A concurrent outside writer, a refresh between reading and submitting a gate, or delayed display until the next refetch is a known window. Keep the existing save guards and retries. No extra read loop or session lifecycle change. TestDesign should turn the named witnesses into the closed checkpoint table and refine the provisional budgets before Code.

## Verification design

### Inspection

At `b333486f5ca9a7e44ddf4f76a50d665f0c49c366` the nine names below are new. Keep every existing assertion. Each V identifies **one** unparameterized method or Vitest case including its controls. Commit and push tests before each fix. Run the same tests on both trees.

| Bodies read | Boundary exercised |
|---|---|
| All eight `ReviewDisputedGateSettlementTests` and their finding, event, quote and host helpers. `ReviewConversationReplies` through `Take`, `BindItems`, `Bind` and replay, `ReviewReplyIntents`, `ReviewThreadSync.Classify`, `ReviewReplyEffects` and the pending claim reader in `ReviewFixVerifier` | V-1–3, R-1. Check the text reaching each finding as well as its classification. |
| All three `ReviewPollingApiTests.DisputedGate.cs` cases, `ThreadSync.DisputableRunAsync`, `FixCheck`, `FindingAsync`, factory reset, pass, node and wait helpers, `AntiphonWebAppFactory` and scripted host, decisions and reviewer in `ReviewEndToEndFakes` | V-4–7, R-2. One real application host, scoped EF writes and fresh HTTP reads. |
| `ReviewDisputes`, `ReviewGateReasons`, response, decision, fix-check, reconcile and recheck paths in `ReviewService`, `ReviewFinishCheck`, verifier effects, service and walk store queries, DTOs and `ReviewFindingSync` | V-4–7, R-3–4. Distinguish an added gate from one absent from the walk graph. |
| `ReviewWorkflowExecutor`, `ReviewWalk`, `FixVerifyAsync`, `ApplyReviewerRowsAsync`, `DeltaAsync`, `ThreadVerdictsAsync` and `ReviewThreadVerdicts.ApplyAsync`. Scoped walk in `ReviewDeckSlideTests`, fixtures in `ReviewReviewerRowsTests`, `ReviewDeltaReviewedHeadTests` and `ReviewThreadVerdictTests` | V-6, R-3. One persisted recheck plus direct calls for mutually exclusive steps. |
| All six cases and `disputeGate` in `GatePanel.disputes.test.tsx`, provider wrapper, `GatePanel`, `gateRules`, `useGateDecision`, `fakeReviewApi.decideGate` and seed 618 | V-8–9, R-5. Observe the request, notice, completed render and demo store separately. |

### Delivery inventory

No new or changed asynchronous delivery or recovery guard. The checker updates a tracked gate in the **existing save**. The reader is the next run-detail request, joined by run ID, gate ID and finding key. In V-6 the existing rounds request commits the recheck and wakes the real workflow executor. Observe its persisted iteration, verdict, finding and original gate. A wake, HTTP success, queue row or change event alone earns no credit. Recovery, summary delivery, outbound thread sync and UI invalidation stay unchanged. GitHub, models and messaging are scripted and client HTTP uses MSW. No queue reliability or session-input claim, so no new busy, eligible, crash, enqueue-failure or UserPrompt cases.

### Proves it works now

**S1 · Unit · `ReviewDisputedGateSettlementTests` · CP-1/2**

- **V-1** `C2599_general_lead_in_cannot_dispute_the_only_named_item`. Use the summary test's open F4/F5, `BodyQuote`, blank line and `The cache policy is by design. F4 fixed in abc1234.` Submit `r9` through `ApplyAsync` as the known PR author, state COMMENTED, after creation, intent model off, capturing events and signals. First assert F4's single action `Fixed` (red `Dispute`), then intent `FixedOrWillFix`, status `WillFix`, exact text `F4 fixed in abc1234.\n\n(pr review r9 F4)` and one matching F4 signal. F5 stays Open with neither. Replay the same source with the same collections and require unchanged IDs and counts.
- **V-2** `C2599_each_item_uses_its_own_key_title_or_location`. Feed `BindItems` one statement `- **F4**: removed; Remove the duplicate import is intentional.\nsrc/Job.cs:42 fixed.` Use distinct key-free titles, F5 titled `Remove the duplicate import`, F7 at `src/Job.cs:42`. Compare count first (red 1, expect 3), then ordered sole keys F4/F5/F7, exact corresponding clauses including punctuation and `Ambiguous=false`. Also pair `F4 and F5 are fixed.` (one binding with both keys) with `- **F7**: by design, see F4` (F7 alone). `F4: fixed. F4: verified. Tests pass.` stays one complete answer. With F5 and F7 sharing the long title, follow a title-only sentence with F4's answer. Only the first binding is ambiguous and has exactly F5/F7 as candidates.
- **V-3** `C2599_only_a_unique_whole_file_names_a_finding`. Give F5 `src/Imports.cs:3` and F4/F7 `src/Service.cs` at different lines. The unquoted answer `` Removed `src/Imports.cs`. `` gives one nonambiguous F5 binding with precisely that text (red zero). In separate calls require zero for the shared file, `Imports.cs`, `lib/src/Imports.cs`, `src/Imports.cs.bak`, `src/Imports.cs:30` and `> src/Imports.cs\n\nThanks.`. Require `Bind` on the bare-file answer to remain null so the manual claim reader cannot use the fallback. An exact location still wins, and an explicit F4 label beats a file reference to F5.

**S2 · Integration · `ReviewPollingApiTests` · CP-3/4**

Use private PRs 25991–25994 respectively with unique thread and reply IDs. Start from `DisputableRunAsync` except for V-7. For V-4/6 add `DisputeThread` on c1, run one `PassAsync`, leave adjudication unanswered, require Disputed F1 and capture the open, unsettled gate. The poll timer is off. No further pass, refresh or close before the assertions. Restore host flags, files and overrides in `finally` and dispose clients. Keep the existing serial reset.

**Last settlement oracle for V-4–6.** Establish the verdict and fresh finding status first. In a new GET of `/api/review-runs/{id}` select the sole DisputedFindings gate, check its ID, then assert `Done` first (red `Unassigned`). Require null decision, populated `decidedAt`, one F1 disputed-finding detail with the specified lowercase status, `settledBy = antiphon[bot]` and the verdict time. Require exactly one trailing `superseded: every disputed finding on it was settled` in both `reasons` and the text details. Compare UTC instants at database precision. The finding DTO omits `UpdatedAt` and outbound sync can advance it later.

- **V-4** `C2599_manual_fix_settles_the_gate_in_the_same_request`. Keep HeadSha and enable file reads. Use C2571's two-line `src/Lease.cs`, `fix_cite_f1 = src/Lease.cs:2` and Choice answers. POST `/api/review-runs/{id}/fix-check` as lee with `fix_f1=not-fixed`, then replace just that answer with `fixed` and POST again. Require each F1 verdict at HeadSha. After the first, check F1 stays Disputed, then its reason remains unset, then the original gate remains open. After the second, require Fixed, last settlement `fixed` at the second iteration-zero `fix-check` node's `startedAt`, still one iteration and AwaitingFixes. The verifier receives this same instant. Avoid `CheckThreadAsync`, which assumes one outbound event.
- **V-5** `C2599_reconcile_settles_a_gate_opened_in_its_own_sync`. Verify no dispute gate. Add the thread **without polling**, enable `CanReadFiles` and `MissingFilesReadAsNull`, remove the HeadSha file entry. POST `/api/review-runs/{id}/reconcile` once. Require unmoved head, F1 verdict `outdated`, Dispute and escalation events, and Outdated without a Fixed event. Same-head reconcile skips model fix verification. The missing file drives the anchor rule. Identify the newly created gate by its sole F1 reason in this run and match its ID to the persisted row. Last settlement is `outdated` at the iteration-zero `review-run-reconcile` node's `startedAt`.
- **V-6** `C2599_wait_recheck_settles_the_original_dispute`. At the iteration-one `await-fixes` wait with no recorded behind head, clear the reviewer script so the same round cannot re-raise F1. Use `pr.Push(FixedHeadSha, FixFiles, FixDiff)`, take the isolated R-3 observations, script Choice `fix_f1=fixed` as in C2571, and POST `/api/review-runs/{id}/rounds` with `{}` before a poll. Await persisted completion of iteration-two `fix-verify` within StepTimeout, failing on a failed run. Never wait for settlement itself. Require wait outcome and iteration trigger `recheck`, unchanged round, FixedHeadSha, successful node reporting one fixed, and Fixed F1. Check `fixed` on the **original** gate with settlement inside the node's start/completion interval. R-3 checks exact transition time. A push reason fails even on a Done gate. Let the executor park before fixture reset.
- **V-7** `C2599_old_gate_default_skips_a_new_dispute`. Use GH336's two major findings and derive both comment IDs from posted keys. Escalate together. POST F1 `Dismiss` with AcceptedRisk as lee, then `Dispute` with new text via `/api/review-findings/{findingId}/responses`. Without sync capture F1's new dispute event ID, event IDs, old `dismissed` reason with actor/time and waiting F2. Check R-4's unknown key refusal. POST to `/api/review-gates/{gateId}/decision` as lee, `decision=Approve` with only `F2=AnotherRound`. Require success and F1 Disputed first (red Dismissed), unchanged event IDs and old reason, no concession signal for the new dispute, F2 Open with `kept` by lee and a Done decision on that gate.

**S3 · Vitest · `GatePanel.disputes.test.tsx` · CP-5/6**

- **V-8** `C2599_uniform_overrides_replace_the_bulk_choice`. Force HTTP, render waiting F5/F10 with `renderWithProviders`. Select `Agree with the author: dismiss the finding` globally. Click `Keep open` inside each row and verify both checked. First decisive assertion on `review-gate-decide` is `Agree with the review: keep the finding open` (red the dismiss label). Submit once. Capture the POST in MSW. Require the gate ID, `decision: 'AnotherRound'` and exact map `{ F5: 'AnotherRound', F10: 'AnotherRound' }`. Return success and await the `notifications.show` title with that same keep-open wording plus `: recorded`. Restore the spy. Rerender Done, both reason outcomes `kept`, both live Open and legacy decision Approve. Inside `review-gate-decided` expect the keep-open label. Remove recorded outcomes and expect the legacy dismiss label.
- **V-9** `C2599_live_status_preserves_settlement_history`. Use F5 accepted by lee at 17:50 UTC on the fixture date, currently Open, and F10 Disputed. Within `dispute-finding-F5` require a whole-word current `open` (red missing), accepted, lee, `10m ago` and no radios. F10 alone gets three choices. Rerender F5 Disputed again and keep its history without choices. Rerender Done with null decision and `superseded: a push moved the head to ccccccc`. Require the decided heading present without `every finding on it was settled` and no active choices. Run R-5's demo check in this case.

### Guards the regression

- **R-1 · CP-1/2.** Keep all eight unit originals. In particular `Items_of_a_reply_bind_to_the_finding_each_names_and_a_finding_quote_still_binds_its_finding` preserves the joint assertion, continuation, labelled cross-reference and quoted F4. Keep body-only silence, the F4/F7 summary, partial and final settlement, no closure during decision, resolver, repeated sync, unknown actor and reopen assertions.
- **R-2 · CP-3/4.** Keep all three `GH336_` methods unchanged. Page dismissal closes immediately as dismissed by lee. Host resolution emits the attributed acceptance event and closes the gate. Opposite choices on the same gate produce upheld/Dismissed and kept/Open.
- **R-3 · inside V-6.** Exercise the remaining D-3 writers without starting other reviews. Before POST, use a fresh disposable factory scope per probe over the parked run. Load subject, nodes, iterations, gate and F1 tracked. Construct `ReviewWalk` as in `ReviewDeckSlideTests` with scoped stores and a second iteration at FixedHeadSha over the same base. Use a private `FakeTimeProvider` starting after the last fixture event and advancing a second per read. Snapshot status, transition `UpdatedAt` and gate details **before** disposing without save. Compare after the main HTTP assertion. For each positive case assert Fixed F1, then detail `fixed`, bot login and time equal to that transition, then gate status. These are step checks only.
  - Collate one `AbfOutstanding` fixed row for F1, no prior verifier verdict. Append an unsettled F2 reason absent from the checked inputs to both reason representations. Require F2 untouched and gate still open. On this disposable gate only, full `Reconcile` with no F2 must instead mark it removed and close. As negatives, apply the same row to initially Open F1 with a stale unsettled reason, then to Disputed F1 with an old `dismissed` reason. Both findings become Fixed. Neither may rewrite that reason.
  - Call `DeltaAsync` with commit statuses disabled on the fake host, the FixVerify node omitted from the local workflow, previous publish present, incremental Lease change and `still_present_f1` probability 0.05. Require one rechecked and fixed, gate Done.
  - Call `ThreadVerdictsAsync` with F1 flagged external, `AutoThreadVerdicts` and `ResolveOthersThreads` enabled in the disposable run's layered policy stamp, live second iteration, readable content covering the cited line and `addressed_f1` probability 0.9. Require addressed and resolved, gate Done. Restore the scripted overrides before the real recheck.
- **R-4 · inside V-7.** Before deciding, send F9 as an override while the gate is open. Expect 422 on `findings` and no change. After the main assertions, seed a second unassigned dispute gate directly for the same run using F1's historical reason and an unsettled reason for now-Open F2. Send explicit Approve for both. Require success, F1 Disputed, F2 Open, then unchanged event IDs for each. Read by the new ID. This separates validation, the settled guard and the live-status guard.
- **R-5 · CP-5/6.** Keep all six GH336 cases, including mixed choices, the waiting-row restriction and the exact all-settled heading. In V-9 use fresh zero-latency demo APIs, fixed time and non-author hmartin. For run 618 spy once on `createSeed` to supply F1 Disputed with an already settled typed F1 reason. Restore the spy immediately after construction. Decide Approve and read F1 back as Disputed with history intact. On the unmodified text-only seed the same action dismisses F1. Mutating the cloned `getRun` result cannot set up this test.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1 · discard general lead-in even for one target | PC-1 |
| G-2 | D-1 · resolve each clause before applying key/title/location priority | PC-2 |
| G-3 | D-1 · distinguish a joint assertion from an explicit label | PC-3 |
| G-4 | D-1 · retain the whole successive answer for one source and key | PC-4 |
| G-5 | D-2 · allow a unique file in answer text | PC-5 |
| G-6 | D-2 · refuse a shared file | PC-6 |
| G-7 | D-2 · require a whole path | PC-7 |
| G-8 | D-2 · never downgrade a wrong line to a file match | PC-8 |
| G-9 | D-2 · keep file-only authority out of shared quote and claim binding | PC-9 |
| G-10 | D-3 · only actual exits settle | PC-10 |
| G-11 | D-3 · manual check projects before save | PC-11 |
| G-12 | D-3 · reconcile sees the just-added gate | PC-12 |
| G-13 | D-3 · walk verifier updates an existing gate outside its loaded graph | PC-13 |
| G-14 | D-3 · reviewer confirmation projects its exit | PC-14 |
| G-15 | D-3 · fallback delta projects its exit | PC-15 |
| G-16 | D-3 · external verdict projects its exit | PC-16 |
| G-17 | D-3 · absence means removed only for a complete input | PC-17 |
| G-18 | D-3 · capture only initially Disputed rows | PC-18 |
| G-19 | D-3 · preserve an already settled reason | PC-19 |
| G-20 | D-3 · attribute checked changes to the bot | PC-20 |
| G-21 | D-3 · use transition time even without a settlement event | PC-21 |
| G-22 | D-4 · validate against all listed keys | PC-22 |
| G-23 | D-4 · only outstanding reasons authorize defaults or overrides | PC-23 |
| G-24 | D-4 · also require live Disputed status | PC-24 |
| G-25 | D-5 · final choices determine button, request and notice | PC-25 |
| G-26 | D-5 · recorded uniform outcome precedes legacy decision | PC-26 |
| G-27 | D-5 · retain history while showing a changed live status | PC-27 |
| G-28 | D-5 · distinguish push from all-settled closure | PC-28 |
| G-29 | S3/D-4 · typed demo reasons restrict which rows can change | PC-29 |
| G-30 | S3/D-4 · preserve the text-only demo fallback | PC-30 |

### Positive controls

**30 guards, 30 mapped, 0 missing, 0 duplicate PC maps.** Each PC has one compiling variant. The Case column identifies the exact method above, including R-3 in V-6, R-4 in V-7 and R-5 in V-9. Run the indicated assertions in order. All rows are `higher-tier-required` (`binding-missing`), **binding required after Code**. Code runs V/R only. Review judges coverage before land. Bind [each recipe](../../mechanical-pc-contract.md) to the confirmed landing, production path, symbol, unique preimage, patch, hashes, command and assertion. Mutation runs **all** controls and checks for gaps.

| PC | Case | Variant and reachability | Decisive red, expected → defect |
|---|---|---|---|
| PC-1 | V-1 | Restore whole-statement binding on a single key in `Items`. Disabling the model exposes the earlier dispute phrase. | F4 action Fixed → Dispute |
| PC-2 | V-2 | Use the whole key match when a label starts the paragraph. Only F4 has an explicit key. | binding count 3 → 1 |
| PC-3 | V-2 | Give any line-leading key exclusive ownership, even before `and`. | joint keys F4/F5 → F4 |
| PC-4 | V-2 | Start a new binding for each repeated key instead of joining adjacent same-key items. | successive F4 answers 1 → 2 |
| PC-5 | V-3 | Return no match at the file fallback. No stronger token exists. | unique count 1 → 0 |
| PC-6 | V-3 | Pick the first file candidate even with two eligible rows. | shared count 0 → 1 |
| PC-7 | V-3 | Allow a preceding slash at the left path boundary. | prefixed path count 0 → 1 |
| PC-8 | V-3 | Permit a numeric line suffix at file fallback after exact place fails. | line 30 count 0 → 1 |
| PC-9 | V-3 | Enable the same file fallback in `Bind` for unquoted text. | direct claim binding null → F5 |
| PC-10 | V-4 | In the checked projection count an unchanged Disputed input as a settled `disputed` reason. The first model answer leaves F1 disputed. | first reason unset → disputed |
| PC-11 | V-4 | Omit the projection in `CheckFixesCoreAsync` only. Both reports and Fixed still persist. | second gate Done → Unassigned |
| PC-12 | V-5 | Force store-only lookup in the reconcile projection. SQL cannot see the added gate before the claimed save. | Outdated gate Done → Unassigned |
| PC-13 | V-6 | Omit the `FixVerifyAsync` projection. No reviewer output, delta fallback or new poll can settle F1. | original gate Done → Unassigned |
| PC-14 | V-6 | Skip the `ApplyReviewerRowsAsync` projection. A sole fixed row is eligible with no verdict. | collate F1 fixed → unset |
| PC-15 | V-6 | Skip the `DeltaAsync` projection. The incremental probe has no verifier node. | delta F1 fixed → unset |
| PC-16 | V-6 | Skip the `ThreadVerdictsAsync` projection. The external probe supplies citation and resolve policy. | external F1 fixed → unset |
| PC-17 | V-6 | Use full removal semantics for checked subsets. The reviewer changes F1 alone. | collate F2 unset → removed |
| PC-18 | V-6 | Include initially Open inputs in the captured set. The fixed reviewer row also closes Open findings. | initially Open reason unset → fixed |
| PC-19 | V-6 | Let the checked projection overwrite historical reasons. Give the last collate probe a dismissed reason. | prior dismissed → fixed |
| PC-20 | V-4 | Store the manual viewer instead of the checker for verified exits. | settledBy antiphon[bot] → lee |
| PC-21 | V-6 | Use the latest event time in the checked projection. The auto-advancing clock separates the reviewer Fixed event from its status write. | collate settledAt = UpdatedAt → later event time |
| PC-22 | V-7 | Drop unknown-key rejection in `DecideDisputedFindingsAsync`. Use an authorized open gate and legal decision. | F9 response 422 → 200 |
| PC-23 | V-7 | Iterate all listed keys regardless of settlement. The new F1 dispute lacks an override. | F1 Disputed → Dismissed |
| PC-24 | V-7 | Drop only the live-status predicate. The second gate lists an unsettled but Open F2. | second F2 Open → Dismissed |
| PC-25 | V-8 | Prefer saved bulk choice for uniform rows in `GatePanel`. Both checked radios still say Keep open. | button keep-open → dismiss |
| PC-26 | V-8 | In `DecidedGate` ignore a singleton outcome set and read the old default. | completed keep-open → dismiss |
| PC-27 | V-9 | Suppress current status when a settlement phrase exists. No title or reason contains “open”. | F5 row open present → absent |
| PC-28 | V-9 | Restore prefix matching for null-decision supersession. The push has exactly that prefix. | all-settled heading absent → present |
| PC-29 | V-9 | In `fakeReviewApi.decideGate` admit every typed key regardless of settlement. F1 is live Disputed. | typed F1 Disputed → Dismissed |
| PC-30 | V-9 | Always require typed membership. The untouched demo seed has only text. | legacy F1 Dismissed → Disputed |

Use the [method-scoped cycle](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451). For V-1–3 use CP-2's project with `--treenode-filter "/*/*/ReviewDisputedGateSettlementTests/<exact method>"`. For V-4–7 use CP-4's project with `--treenode-filter "/*/*/ReviewPollingApiTests/<exact method>"`. Substitute the literal V name, no trailing wildcard, Min 1. For V-8/9 use CP-6's command plus `-t C2599_uniform_overrides_replace_the_bulk_choice` or `-t C2599_live_status_preserves_settlement_history` respectively. Only the named case executes. Retain the filtered-out client roster separately.

One foreground phase at a time. Fresh baseline green, apply only the bound edit and rebuild for red, restore exact bytes even after failure, rebuild for green. Expect exits 0/1/0, one selected, failures 0/1/0 and no selected skips. Only the specified assertion qualifies. Reject stale outputs, missing or extra cases, build, fixture or gate errors and timeouts. Keep separate phase outputs, TRX or Vitest logs, build identities, hashes and restoration records in the assigned external evidence root. Leave snapshot HEAD, index and source unchanged at settlement.

### Out of scope

The limits above stand. No backfill, outside-writer simulation, extra check on an owned path, new transport, broad workflow replay, real model or live GitHub. The manual command shares the tested core. Existing auth, blocker, classifier, retry, close and merge behavior stays with rc. No extra product seam or timing-dependent assertion.

### Existing tests affected

The CARD-1782 `impacted-classes --path` lookup across S1–3 confirms `C1729LayeringGuardTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`, no Windows-only filters. The two direct .NET classes are in the table. Additional derived classes stay with rc under standing rule 8.

- Review unit project — `ReviewBaseMovedScopeTests`, `ReviewCallCapTests`, `ReviewContextPlanTests`, `ReviewConversationRepliesTests`, `ReviewCostFooterTests`, `ReviewCredentialHotReloadTests`, `ReviewCredentialProfileTests`, `ReviewDeltaReviewedHeadTests`, `ReviewDisputesTests`, `ReviewFindingPlacementViewTests`, `ReviewModelCacheManifestTests`, `ReviewPendingRoundsTests`, `ReviewRegexCheckTests`, `ReviewReplyDeferralTests`, `ReviewReviewerRowsTests`, `ReviewRunSectionsTests`, `ReviewShippedDeltaDetectionTests`, `ReviewShippedRangeSelectionTests`, `ReviewSizeTests`, `ReviewThreadVerdictTests`, `ReviewUnreviewedChangeTests`, `ReviewWorkflowOverlayReMergeTests`.
- Antiphon.Tests — `GitHubCodeHostTests`, `ReviewBotRoundLimitGateHoldTests`, `ReviewCallCapWorkflowTests`, `ReviewConversationReplySyncTests`, `ReviewDeckSlideTests`, `ReviewEndToEndApiTests`, `ReviewEvalBudgetTests`, `ReviewEvalsTests`, `ReviewOutboxNodeEffectsTests`, `ReviewPackDispatchApiTests`, `ReviewReviewerActivityTests`, `ReviewRoundComingBehindTests`, `ReviewRunIntakeApiTests`, `ReviewSignInApiTests`.
- Migrations, public DTOs/routes, operation labels, remote script functions and statement budgets — none.

### Cost

- **Ordinary V/R floor (Code) 75 min** = 11 + 11 + 20 + 20 + 8 + 5. Expected execution including build and setup is 2 × (6 Unit + 12 Integration) + 4 cold client + 2.5 warm client = **42.5 min** across six separate commits. The [phase estimates above](#performance-budget) include the one host and schema clone, with the three alternative step paths sharing V-6's data. Allow 15 s for that case. Four isolated project builds and two client invocations. No build reuse across SHAs or projects. One Unit filter per SHA, no shards. Combining the new methods per project saves four Unit and six Integration builds against one build per new method on each tree, about **65 min** at 158 and 542 s per build. No credit for other savings.
- **Mutation floor 804 min** estimated serial. Per phase PC-1–9 cost 9 × 6 min, PC-10–24 cost 15 × 12 min and PC-25–30 cost 6 × 4 min including fresh builds, gates and setup. Baseline 258 + mutant red 258 + restore and check 30 (1 each) + restored green 258. **Combined floors 879 min**, expected execution 846.5 min. Add launcher bootstrap if cold (allow 2 min once per worktree, about 65 s on the first impact lookup and 41 s to build the importer here), admission, binding, discovery and reporting separately. No multi-control batch. Each phase is a separate selection. Any selection, batch or run forecast or observed over 30 min goes to Debug with SHA, host/load, run ID, filter and timing.
- **Calibration.** Twice the 69-row paired p95 of 312.48 s rounds up to 11 min. The small polling proxy tops out at 598 s including build, hence 20 min. Use 8 min for the cold client run and 5 min with dependencies installed. These are provisional allowances under CARD-2599/CARD-1404, with no exact-filter or Windows p95. Collect red, green and first three comparable rc observations per OS as above. Keep existing 60 s fixture and 20 s Vitest guards. Separate build/driver targets remain 577/51 s for Unit and provisionally 1,200/240 s for Integration. The CLI shares a single override for build and driver. Manifest import warns about the 60 min Integration default, which the single-row commands below replace. Use the build cap for both and report driver overruns separately.
- **[R10/R11](../../test-performance-standards.md#r10-cheap-seams).** Every new case starts **0 setup / 0 product / 0 teardown** children on Linux and Windows, including indirect launchers. Windows launch penalty per case is 0 s. Charge one build, test driver and host plus SDK workers per .NET row, database bootstrap once per Integration run. Allow 6–8 warm client starts (shell, launcher, Node tools and worker, about 3.6–4.8 s on slow Windows), plus cold npm and descendants once. Record actual child counts. No real CLI contract, command-text assertions or new process limiter. Unit cases own their lists and can overlap. Keep polling serialized under `ReviewEndToEnd` for singleton fakes. Keep client cases sequential with fresh providers, reset MSW handlers, mode and spies.
- Use tiny strings and two or three finding keys. Only recheck needs two iterations. Reuse posted IDs, verdict inputs and the keyed change set. An item × finding scan or a row × finding search can quadruple if both dimensions double. Keep the gate projection linear, without per-item queries or saves. No sleep or product deadline changes. Keep existing cancellation and completion signals. Retain the phase, dependency, external-call and unknown-time accounting above. No missing seam or unbudgeted selection.

### Checkpoints

Portable Any lane. One row per committed and pushed `After` in table order. Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-18-card-2599-disputed-findings-plan.md --after <After> --expected-source-sha <full-HEAD-SHA> --row-timeout <cap>` with caps **10m, 10m, 20m, 20m, 8m, 5m** respectively. These override imported 33/33/60/60/24/15 min defaults. On exit 75 continue `scripts/antiphon checkpoints wait <run-id>` until terminal. Exit 4 is unrun. Keep derived execution totals `max(30, 2 × sum + 10)` = 32/32/50/50/30/30 min per selection. Admission ≤45 min per acquisition, independent wall caps 77/77/95/95/75/75 min. Whole-table derivation 160 min is arithmetic only. Never combine the six trees.

Retain unedited CHECKPOINT lines, SHA and slot provenance, each fresh TRX and exact executed identities under its ignored run directory. For command rows Min is n/a. Require clean typecheck and lint, verify Vitest's eight identities and exit banner, and retain `logs/client-tests.log` per run before overwrite. Zero selected skips throughout. Red requires exit 1 at **only** the specified new assertions. An unexpected pass, earlier failure, timeout, missing or extra test invalidates the proof. Green requires exit 0 with the same roster.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.Review.Tests -> bin-c2599-unit-red/` | replies-red | `/*/Antiphon.Tests.Review/ReviewDisputedGateSettlementTests/*` | V-1, V-2, V-3, R-1 | 11 executed, 8 pass, 3 new fail | 11 | 11 |
| CP-2 | S1-green | `tests/Antiphon.Server.Review.Tests -> bin-c2599-unit-green/` | replies-green | `/*/Antiphon.Tests.Review/ReviewDisputedGateSettlementTests/*` | V-1, V-2, V-3, R-1 | 11 executed, 11 pass, 0 failed | 11 | 11 |
| CP-3 | S2-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2599-api-red/` | settlement-red | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/(C2599_*)|(GH336_*)` | V-4, V-5, V-6, V-7, R-2, R-3, R-4 | 7 executed, 3 GH336 pass, 4 new fail | 7 | 20 |
| CP-4 | S2-green | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2599-api-green/` | settlement-green | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/(C2599_*)|(GH336_*)` | V-4, V-5, V-6, V-7, R-2, R-3, R-4 | 7 executed, 7 pass, 0 failed | 7 | 20 |
| CP-5 | S3-red | n/a | panel-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review src/features/review/run/GatePanel.disputes.test.tsx` | V-8, V-9, R-5 | 8 selected, 6 pass, 2 new fail | n/a | 8 |
| CP-6 | S3-green | n/a | panel-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review src/features/review/run/GatePanel.disputes.test.tsx` | V-8, V-9, R-5 | 8 selected, 8 pass, 0 failed | n/a | 5 |
