# CARD-2413 · Settle a Disputed finding

GitHub [#228](https://github.com/michal-ciechan/Antiphon/issues/228) is read-only: do not comment, label, or close it. Inspected this checkout at `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`, which is `origin/master` and includes `041ffe85d` (CARD-2412). A Disputed finding is still never settled. This plan does not add a session that waits for input.

`git log -S Disputed` on `ReviewService`, `ReviewFixVerifier`, `ReviewThreadSync`, and `ReviewRoundsPolicy` shows the status being recorded and treated as open. Nothing on master concedes it, upholds it, or opens a `DisputedFindings` gate. `ReviewDecideSteps.GateKindOf` (`server/Application/Review/Execution/ReviewDecideSteps.cs:503-506`) parses a node's `gateKind` param and otherwise returns `ApprovalGate` or `ReviewGate`. This slice adds no workflow node, so nothing sets `DisputedFindings` there.

## Ground truth

| What the card assumes | What `041ffe85` does |
|---|---|
| A dispute is recorded and then never settled. | `ReviewThreadSync.Apply` (`server/Application/Review/ReviewThreadSync.cs:94-97`) sets `Disputed` on a `Dispute` action while the finding is `Open` or `WillFix`. The comment at `:71-73` says a claim never closes a finding. `ReviewConversationReplies` (`server/Application/Review/ReviewConversationReplies.cs:221`) copies that assignment for a PR comment. |
| The finding keeps blocking. | `ReviewRoundsPolicy.OpenStatuses` (`server/Application/Review/ReviewRoundsPolicy.cs:56-57`) includes `Disputed`. `IsBlocking` (`:178-188`) returns false only when the status is outside that list. `ReviewService` has the same three statuses at `:81`. |
| The fix check replies "Still present … after the author's change". | `ReviewFixVerifier` asks every open finding, including `Disputed` (`server/Application/Review/ReviewFixVerifier.cs:205-207`), the question tells the model not to rely on replies (`:366-367`), and a not-fixed answer posts `Still present at {head} after the author's change` (`:871-873`). |
| Reconcile can say the same thing in another sentence. | `ReviewFinishCheck.CheckAsync` (`server/Application/Review/ReviewFinishCheck.cs:59-104`) walks the same open statuses and, when `replyStillPresent` is set, posts `Still present in {head} at {path}:{line}`. |
| The only ways out are resolving the thread, or dismissing in the UI or API. | A resolved thread sets a non-blocker to `Accepted` (`ReviewThreadSync.cs:256-284`). A blocker stays open. `ReviewService.Apply` (`ReviewService.cs:2453-2488`) dismisses on `Dismiss` or `NotABlocker`. Neither runs because a reply was classified `Dispute`. |
| No server code adjudicates, and no step creates a `DisputedFindings` gate. | The kind exists (`server/Domain/Enums/ReviewEngineEnums.cs:178`) and has a title (`server/Application/Review/ReviewDtos.cs:134`). `AllowedDecisions` (`ReviewService.cs:3049-3057`) returns an empty list for that kind, so `CannotDecideReason` (`:3069-3078`) answers "This gate's decisions are not supported yet". `DecideAsync` (`:2832-2976`) would also move the run: `Close` sets `ReviewRunStatus.Closed` (`:2924-2930`). |
| Design section 6 says concede, hold, or escalate. | `docs/features/012-review-engine/design.md:1022-1023`. `ConcededDisputesAsync` (`server/Infrastructure/Data/ReviewWalkStore.cs:54-56`) only counts a `Dismissed` finding that already has a `Dispute` event. The count feeds `HumanRequiredConcededDisputesAtLeast` (default 2). Nothing produces the dismissal from the dispute. |

Existing tests affected under the CARD-1782 categories (migrations, public DTOs and routes, operation labels, remote script functions, statement budgets): none. `POST /api/review-gates/{id}/decision` is unchanged. `ReviewOpenGateDto` already titles this kind.

## Decisions

| ID | Decision and reason | Rejected |
|---|---|---|
| D-1 | Default `Review:Policy:Disputes:Mode` is `gate`. Recording `Dispute` never leaves `Disputed`, at every severity. A major is not silenced by the author's reply. The same default applies to a minor or a nit, so there is one rule. | `accept` for non-majors. That is a second policy, and the conservative default would no longer be one mode. |
| D-2 | Settlers are a human gate decision, or a model only when Mode is `model`. The model question has two choices, `dismiss` and `uphold`. The dispute reason is passed only through `ReviewStateTemplate.Untrusted` (do not edit that file), capped at 400 characters. `dismiss` applies only when `Confidence` is at least `0.8`. A lower or missing confidence, any other value, a refusal, or a chain failure does not dismiss: that finding is gated. Uphold at any confidence leaves the finding `Disputed`. | A configurable threshold. A repo could set it to 0 and let a weak answer dismiss a major. Folding the judgment into the fix-check question. That question is about the code and tells the model to ignore replies. |
| D-3 | A blocker, or a finding that bypasses the round bar (`BypassesRoundBar`, or a flag in `EffectiveBypassCategories`), is never model-dismissed. It is gated even in `model` mode. Design section 6 and D-35: the adjudicator cannot concede these alone. | Letting `model` dismiss a blocker. `Dismiss` on an open blocker already throws `review_blocker_open`. |
| D-4 | One open `DisputedFindings` gate per run, `NodeId` null, reasons `F1` and so on. A later unsettled finding appends its key once. Human `Approve` settles every still-unsettled key on that gate. Human `Close` upholds them. `AnotherRound` is refused. Neither decision changes `run.Status`, `run.Round`, `run.Stage`, or the workflow node. The author still cannot decide (`CannotDecideReason`). | A new workflow node. That parks every in-flight run's pinned graph. Reusing `DecideAsync`'s run switch. `Close` would close the review (`ReviewService.cs:2771-2775`), which `docs/features/012-review-engine/test-backlog-ui.md:45` already forbids for this kind. |
| D-5 | `Approve` on a non-blocker sets `Dismissed` with action `Dismiss`. On a blocker it sets `Dismissed` with action `NotABlocker`. The reason category is the dispute event's intent: `FalsePositive` stays `FalsePositive`, `ByDesign` stays `ByDesign`, anything else is `AcceptedRisk` (the only three `NotABlocker` accepts). A concede writes one `reply-intent` learn signal, classifier `dispute-settlement`. `Close` writes action `Reply`, status stays `Disputed`, and writes no learn signal. | Implementing the `clearBlocker` trust TODO in `Apply`. A new status value. Both need a column or a trust system this slice does not have. |
| D-6 | Unsettled means status `Disputed` and no event whose text contains `(dispute settlement {key} upheld)`. The fix check and the finish check skip those findings: no question and no "still present" reply. An upheld finding stays in `OpenStatuses`, so the round bar and publish treat it as open. Its not-fixed reply is `Still present at {head}{at}; the dispute was upheld and the finding stands ({by}).` and does not say "after the author's change". A dismissed finding is outside `OpenStatuses`, so the bar, publish, and both checks drop it. `ConcededDisputesAsync` then counts it, unchanged. | Removing `Disputed` from `OpenStatuses`. An upheld major would stop blocking. A new publish renderer. The open list already shows a `Disputed` finding. |
| D-7 | The notice and the outcome are finding events with `SyncState` `Pending`, saved in the same `SaveChanges` as the sync or the decision. Finding sync posts them. No code-host write happens inside `Apply`. A second apply that sees the marker or the open gate's key adds nothing. `DecideDisputedFindingsAsync` takes `ReviewWalkStore.LockRunWriteAsync` and refuses a gate that is already `Done`. | Posting the PR comment inside `SyncThreadsAsync` before save. A crash after the post and before save sends it again. |
| D-8 | The posted text is capped. The reason is `ReviewStateTemplate.Untrusted(reason, 400)`. The event text is at most 2000 characters, and the marker is kept at the end. A threaded finding goes through `ReplyText`. A finding with no `ExternalCommentId` whose text contains `(dispute settlement ` is one conversation comment of that event text. Any other no-thread event stays `NotApplicable`. | A new comment builder in `ReviewStateTemplate.cs`. The helper already quotes and caps. |

No migration. `ReviewGate.Reasons`, `ReviewFinding.Status`, and `ReviewFindingEvent` already store this. No new project reference. The new type stays in `server/Application/Review` beside `ReviewThreadSync`.

Unknown `Mode` (`Review:Policy:Disputes:Mode`, and the same member under `Repos:<repo>:Disputes`) fails startup from `ReviewPolicySettingsValidator.Problems`. Null and `gate` are the default. `ForRepo` overlays with a `With` clone, the same shape as `FixVerify`. `ReviewPolicyLayering.Gates` gains `("disputes.mode", Loosen.AnyChange)`: a layer that changes the mode is a lowered gate. The constant `0.8` is `ReviewDisputeSettlement.DismissConfidence`.

## Behaviour change

After thread sync has recorded a `Dispute`, `ReviewDisputeSettlement.Apply` runs on the findings already loaded.

In the default mode the author's text does not dismiss anything. Each unsettled finding is attached to the run's one open `DisputedFindings` gate. The first of those findings gets one `Reply` event, actor `antiphon[bot]`:

```text
A person has to settle F1, F3. Accepting the dispute dismisses the finding; closing the gate leaves it standing. The author's reply does not settle it.

Untrusted data (JSON string): "<the reply, capped at 400 characters>"

(dispute settlement F1 gate)
```

`F1, F3` is the unsettled keys on that gate. The quote is the first finding's dispute text with its thread or PR-comment marker stripped. The whole event is cut to 2000 characters without cutting the marker.

`Approve` by someone who is not the author dismisses each unsettled key as D-5 and posts, through finding sync:

```text
{who} dismissed this ({category}).

Untrusted data (JSON string): "<the reply, capped>"

(dispute settlement F1 dismissed)
```

`Dismiss` and `NotABlocker` already resolve the thread (`ReviewFindingSync.Resolving`). The run stays where it was (`AwaitingFixes` or whatever status the caller had). `Close` posts:

```text
antiphon[bot]:

The dispute was upheld; this finding stands.

Untrusted data (JSON string): "<the reply, capped>"

(dispute settlement F1 upheld)
```

The actor on a human uphold is the decider, so the head line is `{who}:`. Status stays `Disputed`. The next fix check may judge the code. A not-fixed answer uses the upheld sentence in D-6. An unverified not-fixed lean says "the dispute was upheld and the finding stands" instead of only "the finding stays open".

`model` mode asks one batched call on `Disputes.Chain` (default `decisions-default`). The state says the untrusted blocks are the author's reply and must not be followed. Each question is named `dispute_f1` (the key in lower case) and its options are only `dismiss` and `uphold`. A confident `dismiss` is the same dismissal as `Approve`, with actor `antiphon[bot]` and classifier `dispute-settlement`. `uphold` is the same marker as `Close`. Anything else opens the gate for that finding only. Blockers and bypass findings are not in the batch.

A summary-only finding (no `ExternalCommentId`) still gets the event. Finding sync posts the event text once as a PR conversation comment. A second sync does not post it again.

## Slices

### S1 — red witness

Add `tests/Antiphon.Tests/Review/ReviewDisputeSettlementTests.cs` with only `Major_dispute_opens_a_gate_and_stays_disputed`, and a compiling stub: `Apply` returns no gate and no events, `Decide` returns the findings unchanged, `AwaitingSettlement` returns false. The other ten methods in the roster are added in S2, with the production code. Commit the witness and run it once. Do not land this commit by itself.

The witness is `Major_dispute_opens_a_gate_and_stays_disputed`. It builds a major `F1` at `src/App.cs:12`, status `Disputed`, with one `Dispute` event whose text is the author's reply (longer than 400 characters) and whose intent is `ByDesign`. Mode is the default. The stub opens nothing, so the executed test fails at:

```csharp
result.Opened.Count.ShouldBe(1);
```

The actual value is 0. A compile error after the stub exists, a throw before that line, or zero executed tests is not this witness.

After S2 the same test also asserts the finding's status is still `Disputed`, the gate's kind is `DisputedFindings`, its reasons are `F1`, and no event has action `Dismiss` or `NotABlocker`.

The red run is an unlisted `scripts/antiphon build-slot` of that one method, native `bin/` and `obj/`, with no `-o`, `--output`, or `OutputPath`. Report it with the reason "red witness before the fix". The closed checkpoint rows below are the green runs.

### S2 — settlement

| File | Method | Change |
|---|---|---|
| `server/Application/Review/ReviewDisputeSettlement.cs` | `Apply`, `Decide`, `AwaitingSettlement` | New. D-1 through D-8. |
| `server/Application/Settings/ReviewPolicySettings.cs` | `Disputes`, `ForRepo` | New nested settings, default mode `gate`, chain `decisions-default`. `ForRepo` overlays with `With`. |
| `server/Application/Review/ReviewPolicySettingsValidator.cs` | `Problems` | Refuse a mode other than `gate` or `model`. |
| `server/Application/Review/ReviewPolicyLayering.cs` | `Gates` | One row, `disputes.mode` as `Loosen.AnyChange`. |
| `server/Application/Review/ReviewFixVerifier.cs` | `VerifyAsync`, `Apply` | Skip `AwaitingSettlement`. Upheld not-fixed wording in D-6. |
| `server/Application/Review/ReviewFinishCheck.cs` | `CheckAsync` | Skip `AwaitingSettlement` before the still-present note. |
| `server/Application/Review/ReviewFindingSync.cs` | `SyncAsync` | D-8's conversation comment for a settlement event with no thread. |
| `tests/Antiphon.Tests/Review/ReviewDisputeSettlementTests.cs` | the roster below | Replace the stub expectations. |
| `tests/Antiphon.Tests/Review/ReviewFixVerifierTests.cs` | the two methods below | One skip, one upheld wording. Reuse `Host`, `Verifier`, `Scope`, and `Finding`. |
| `tests/Antiphon.Tests/Review/ReviewFindingSyncUnitTests.cs` | the two methods below | A scripted host that can post a conversation comment. The class's two existing methods stay. |

Do not edit `ReviewThreadSync.cs`, `ReviewConversationReplies.cs`, `ReviewStateTemplate.cs`, `ReviewSelectionSteps.cs`, `ReviewRoundsPolicy.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, or `HostStats*`. Do not edit `CreateRunAsync`.

Roster in `ReviewDisputeSettlementTests`, each one `[Test]`, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Major_dispute_opens_a_gate_and_stays_disputed` | The red witness. |
| `Blocker_and_bypass_are_gated_when_the_model_would_dismiss` | Mode `model`. The model would answer `dismiss` at 0.95. A blocker and a bypass finding stay `Disputed`, a gate is opened, and neither key is a model question. |
| `Model_dismiss_quotes_the_capped_untrusted_reply` | Mode `model`. A major, answer `dismiss` at 0.91. Status `Dismissed`, action `Dismiss`, category `ByDesign`, one learn signal, classifier `dispute-settlement`, text contains `Untrusted data (JSON string):` and `(dispute settlement F1 dismissed)`, text does not contain the uncapped tail, length at most 2000. The question's options are only `dismiss` and `uphold`. |
| `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` | Answer `uphold` at 0.4. Status stays `Disputed`, action `Reply`, marker `(dispute settlement F1 upheld)`, no learn signal, no gate. |
| `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` | A missing answer, a `dismiss` at 0.79, and a chain exception each leave the finding `Disputed` and open one gate. Applying the gate result again leaves one gate and one notice event. |
| `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` | `Decide` `Approve`: the non-blocker is `Dismiss` / `Dismissed`. Three category rows: `FalsePositive` stays `FalsePositive`, `ByDesign` stays `ByDesign`, anything else is `AcceptedRisk`. The blocker is `NotABlocker` / `Dismissed`. Each concede writes one `reply-intent` learn signal, classifier `dispute-settlement`. The result carries no run-status change. `AnotherRound` is refused. |
| `Close_upholds_without_a_dismissal` | `Decide` `Close`: each key stays `Disputed`, marker `upheld`, no `Dismiss` event. |
| `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` | `ReviewFinishCheck.CheckAsync` with `replyStillPresent` true and the anchor still in the file. An unsettled dispute adds no event. An upheld dispute may add `Still present in`. A `Dismissed` sibling adds no event. |
| `Unknown_dispute_mode_is_refused_and_the_default_is_gate` | `Problems` names `Review:Policy:Disputes:Mode`. A new `ReviewPolicySettings` has mode `gate`. |
| `Upheld_dispute_stays_above_the_round_bar` | Default policy, round 1, major, confidence 0.9. `Disputed` is in `ReviewRoundsPolicy.OpenStatuses` and `IsBlocking` is true. `Dismissed` is not in that list and `IsBlocking` is false. No database and no process. |
| `Changing_disputes_mode_is_a_lowered_gate` | `ReviewPolicyLayering.Resolve` with `mayLowerGates: false` and `{ "disputes": { "mode": "model" } }` throws `ForbiddenException` whose message contains `disputes.mode`. `ForRepo` returns `model` when that repo sets it and `gate` when the repo entry omits it. |

`ReviewFixVerifierTests` gains two `[Test]` methods, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Unsettled_dispute_is_not_asked_and_posts_no_still_present` | The harness of `Confident_verdicts_fix_keep_open_or_outdate_findings_and_leave_untouched_ones_alone`, with `F1` status `Disputed` and no upheld marker, and an ordinary open `F2` on the same changed file. No `fix_f1` question. No event on `F1`. `F2` is still asked. |
| `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` | The same shape, `F1` upheld, model answers `not-fixed` at 0.91. The reply contains `the dispute was upheld and the finding stands` and does not contain `after the author's change`. Status stays `Disputed`. |

`Summary_only_settlement_is_one_capped_conversation_comment` puts two pending events on findings with no `ExternalCommentId`: one settlement marker, one ordinary `Reply`. The host records one conversation comment, the settlement text, and that event becomes `Synced`. The ordinary event stays `NotApplicable`. `Summary_settlement_stays_pending_when_the_post_is_unavailable` uses the same host, and `PostConversationCommentAsync` throws `CodeHostException` of kind `Unavailable`. The settlement event stays `Pending` and is not `Synced`.

### S3 — ReviewService, last

Do this slice after S2. CARD-2410 is already on this base, so S3 does not wait for task `0c0ce7c1`. It is the only edit to `ReviewService`.

| Method | Change |
|---|---|
| `SyncThreadsAsync` | After the conversation-reply try/catch (`ReviewService.cs:2054-2072`) and before the return at `:2074`, call `Apply` on the findings just loaded. A null policy member means the default mode. Do not call `Apply` before that try. |
| `AllowedDecisions` | `DisputedFindings` allows `Approve` and `Close` only. The method is `ReviewService.cs:3049-3057`. |
| `DecideAsync` | Immediately after the learn-proposal return (`:2835-2836`), a `DisputedFindings` gate returns `DecideDisputedFindingsAsync` and does not enter the transition switch (`:2883-2931`). CARD-2410 has landed on this base: keep the return ahead of the head-moved checks (`:2850-2854` and `:2946-2964`) and ahead of `BeforeDecideWriteLockAsync` (`:2856-2858`). |
| `DecideDisputedFindingsAsync` | New. Load the run and its disputed findings, refuse the author and `AnotherRound`, apply `Decide`, call the existing `BeforeDecideWriteLockAsync` seam (null in production) and then save under `LockRunWriteAsync`. Under that lock, re-read the gate and refuse `review_gate_decided` when it is already `Done`. Publish and return the run. Do not call `PostGateDecisionAsync`. Do not assign `run.Status`, `run.Round`, `run.Stage`, or `run.BehindHeadSha`. |

Do not edit `RefreshAsync`, `CreateRunAsync`, or `HoldBotRoundLimitHeadAsync`. CARD-2410 has already landed `HoldBotRoundLimitHeadAsync` and the `DecideAsync` head-moved checks on this base (`20fd22a49bfd2c5b1da89f04b94e81d0b15495ef`); do not add another copy. Replay only the early return onto that landed body.

`tests/Antiphon.Tests/Review/ReviewDisputeGateApiTests.cs` is Integration, `[NotInParallel("c2413-dispute-gate")]`, `[ParallelLimiter<ProcessSpawnLimit>]`, one class factory of the same kind as `ReviewConversationReplySyncTests.Factory`, including `AllowViewerHeader` and `DefaultViewerLogin` `ops`. The inserted run's author is `author`, status `AwaitingFixes`. Six `[Test]` methods, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Sync_opens_one_gate_for_a_disputed_major` | `SyncThreadsAsync` on that run, thread list empty, no new comment. One `DisputedFindings` gate, reason `F1`, status still `Disputed`. A second call leaves one gate. |
| `Summary_dispute_in_the_same_sync_opens_the_gate` | The finding starts `Open` with no `ExternalCommentId`. The scripted host's thread list is empty and it returns one conversation comment `F1: by design.` (the reply fast path, no model call). That one `SyncThreadsAsync` leaves the finding `Disputed` and opens one `DisputedFindings` gate whose reason is `F1`. |
| `Approve_dismisses_the_finding_and_the_run_stays_put` | `POST /api/review-gates/{id}/decision` with `{ decision: "Approve" }` as `ops` returns 200. The finding is `Dismissed`. The run status is still `AwaitingFixes`. |
| `Close_upholds_and_the_run_stays_put` | The same call with `Close` returns 200. The finding stays `Disputed` and has the upheld marker. The run status is still `AwaitingFixes`. The seeded `BehindHeadSha` is unchanged. |
| `Author_cannot_decide_a_disputed_findings_gate` | The same POST as `Approve`, with header `X-Review-Viewer: author`. The repo is not in `AuthorMayDecideRepos`. Status 403 and the body contains `You are the author`. The finding stays `Disputed`. |
| `Decided_gate_lost_under_the_run_lock_is_refused` | `ReviewService.BeforeDecideWriteLockAsync` marks that gate `Done` and saves it in a second scope, then the test clears the seam. `Approve` as `ops` returns 409 and the body contains `review_gate_decided`. The finding stays `Disputed`. |

Commit this class before the `DecideAsync` edit. Run `Approve_dismisses_the_finding_and_the_run_stays_put` once, unlisted. It fails at `StatusCode.ShouldBe(HttpStatusCode.OK)` with actual 403, because `AllowedDecisions` is empty. Reason: "a DisputedFindings gate cannot be decided yet". A throw before that assertion, or zero executed tests, is not this witness.

## Performance budget

`ReviewDisputeSettlementTests` matches `ReviewReplyIntentsTests`: in-memory findings, a fake decision delegate, no database, no code host, no clock wait, and no process start. `ReviewFixVerifierTests` is the same shape (scripted host, scripted model). `ReviewFindingSyncUnitTests` is an in-memory store. There is no measured p95 for these classes. The 12-minute row estimate is provisional (test-performance standard R5). It covers one `tests/Antiphon.Tests` compile plus the three classes. The case phase budget is 30 seconds. A case phase over 30 seconds is a defect, not a reason to raise the estimate. Do not add a `[Timeout]`.

No fixture is shared or started for the unit row. Phases that do not exist (container, migration, HTTP, CLI) stay absent, not zero. The checkpoint TRX and the row's phase lines are the recording. Slot wait is unknown until the row runs and is reported separately from the case phase. The integration class uses one shared web-factory fixture per run.

The production work adds one decision call only when Mode is `model`, on the sync that already classifies replies, and one gate row in the default mode. The unit tests do not call a code host except the two verifier methods and the two finding-sync methods, which use in-memory fakes. Each of those tests starts zero child processes.

Category is server. No new project. Neither row is over 30 minutes, so neither needs a Debug task. The green CP-1 receipt replaces the CP-1 provisional estimate. If that receipt's case-phase p95 is over 15 seconds, file a follow-up rather than widening the row. CP-2 builds again after S3 and then starts one shared web factory. Its case phase has the same 30-second defect line. Host startup is fixture time, not case time. The refined minutes are in `### Cost`.

## Verification design

Appended at base `20fd22a49bfd2c5b1da89f04b94e81d0b15495ef`. `041ffe85` is an ancestor. `ReviewService` drifted after that inspection because CARD-2410 landed (`645a90c720`, `db2feae5c9`, `4e3bfb2e7b`). Object `1b34b069` is not in this clone. The CARD-2164 overlay surface on this base is `CreateRunAsync` (`ReviewService.cs:234-386`, layer selection at `:286` and the overlay stack through `:386`). This slice does not edit it.

### Inspection

- `ReviewService.SyncThreadsAsync` `:1987-2075`, conversation try/catch `:2054-2072`, return `:2074`, findings loaded `:2029`. Insertion is after the try and before the return. Maps to V-16, V-17, R-17, R-30.
- `ReviewService.DecideAsync` `:2832-2976`. Learn-proposal return `:2835-2836`. CARD-2410 head-moved checks `:2850-2854` and `:2946-2964`. Seam `:2856-2858`. Switch `:2883-2931`, including `Close` clearing status and `BehindHeadSha` at `:2924-2930`. Lock transaction `:2936-2968`. Maps to V-18, V-19, V-20, V-21, R-18, R-19, R-20, R-22.
- `AllowedDecisions` `:3049-3057` returns `[]` for `DisputedFindings`. `CannotDecideReason` `:3069-3078` returns `You are the author` before the empty-decision sentence. Maps to V-20, R-19, R-20.
- `OpenStatuses` at `ReviewService.cs:81-82` and `ReviewRoundsPolicy.cs:56-57` both include `Disputed`. `IsBlocking` `:178-188`. `ReviewDecideSteps.GateKindOf` `:503-506` parses a named `gateKind` and otherwise returns `ApprovalGate` or `ReviewGate`. No new workflow node. Maps to V-10, R-25, R-26.
- `ReviewFixVerifier.VerifyAsync` open query `:205-207` and the not-fixed sentence `:873`. `ReviewFinishCheck.CheckAsync` `:59-104`. Maps to V-8, V-12, V-13, R-12, R-13, R-14.
- `ReviewFindingSync` pending loop `:56-97`. A missing `ExternalCommentId` is `NotApplicable` today. `ReviewStateTemplate.Untrusted` `:728-738` caps and quotes. `ConcededDisputesAsync` (`ReviewWalkStore.cs:54-56`) counts a `Dismissed` finding that already has a `Dispute` event. Maps to V-3, V-14, V-15, R-5, R-15, R-16, R-27, R-29.
- `ReviewThreadSync` `:71-73` and `:94-97`, and `ReviewConversationReplies`, stay as they are. A summary comment `F1: by design.` is the regex fast path (`ReviewThreadSync.Classify` `:235`, `ReviewReplyIntents.FastPath`). Maps to V-17, R-30.
- `ReviewPolicyLayering.Gates` `:768-786` has no `disputes.mode` row. `ForRepo` `:379-428` clones `FixVerify` and does not yet clone a disputes member. Maps to V-9, V-11, R-23, R-24, R-31.
- Excluded from V/R: `CreateRunAsync` and `SelectIntakeRevisionAsync` (CARD-2164 overlay). S3's diff must not touch them. `ReviewService.OpenStatuses` is private and is not an edit; the round bar reads `ReviewRoundsPolicy.OpenStatuses`. GitHub #228 is not commented, labelled, or closed.

### Delivery inventory

One new delivery. The producer is `ReviewDisputeSettlement.Apply` or `Decide`, which adds a finding event at `SyncState` `Pending` in the same `SaveChanges` as the gate or the decision. The destination is the code host, through `ReviewFindingSync`: `ReplyText` when the finding has `ExternalCommentId`, and one conversation comment when it does not and the text contains `(dispute settlement `. The persistence boundary is that save. Recovery: a crash before the save leaves no row and the next sync runs `Apply` again (V-1); a crash after the save leaves `Pending` and finding sync posts once (V-5's second apply); a conversation post that throws `Unavailable` leaves `Pending` (V-15). The observable receipt is the scripted host's recorded comment and the event moving to `Synced`, keyed by the finding key plus the marker. There is no new queue and no session input, so there is no `UserPrompt` transcript. The scripted host is the substitute for the code host. A request row, a gate insert, or `Pending` alone is not the receipt. V-14 is the posted receipt. V-16 is the durable gate row after sync, and that test expects no new comment because `Apply` does not post.

### Proves it works now

- V-1: Default mode opens one `DisputedFindings` gate and leaves a major `Disputed`. | unit, in-memory findings, fake delegate, no process | `Major_dispute_opens_a_gate_and_stays_disputed` | `Opened` count 1, status `Disputed`, reasons `F1`, no `Dismiss` or `NotABlocker`.
- V-2: A blocker and a bypass finding stay gated when the model would dismiss. | unit, mode `model`, scripted answer `dismiss` at 0.95 | `Blocker_and_bypass_are_gated_when_the_model_would_dismiss` | both stay `Disputed`, a gate opens, neither key is a question.
- V-3: A confident model dismiss quotes the capped untrusted reply. | unit, major, `dismiss` at 0.91, reply longer than 400 characters | `Model_dismiss_quotes_the_capped_untrusted_reply` | `Dismissed`, action `Dismiss`, category `ByDesign`, one `reply-intent` signal classifier `dispute-settlement`, text contains `Untrusted data (JSON string):` and `(dispute settlement F1 dismissed)`, the uncapped tail is absent, length at most 2000, options are only `dismiss` and `uphold`.
- V-4: Uphold leaves the finding `Disputed`. | unit, `uphold` at 0.4 | `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` | status `Disputed`, action `Reply`, marker `(dispute settlement F1 upheld)`, no learn signal, no gate.
- V-5: A missing answer, a `dismiss` at 0.79, or a chain exception opens one gate and a second apply adds nothing. | unit | `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` | status stays `Disputed`; one gate and one notice after the second apply.
- V-6: Human `Approve` dismisses, keeps the three categories, and does not move the run. | unit | `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` | non-blocker `Dismiss`/`Dismissed`; `FalsePositive` and `ByDesign` stay themselves; any other intent is `AcceptedRisk`; blocker action `NotABlocker`; one learn signal per concede; no run-status change; `AnotherRound` refused.
- V-7: Human `Close` upholds. | unit | `Close_upholds_without_a_dismissal` | each key stays `Disputed`, upheld marker, no `Dismiss` event.
- V-8: The finish check skips an unsettled dispute, may note an upheld one, and skips a dismissed one. | unit, `replyStillPresent` true, anchor still in the file | `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` | no event on the unsettled finding; an upheld finding may contain `Still present in`; a `Dismissed` sibling has no event.
- V-9: An unknown mode is refused and the default is `gate`. | unit, no host | `Unknown_dispute_mode_is_refused_and_the_default_is_gate` | `Problems` contains `Review:Policy:Disputes:Mode`; a new `ReviewPolicySettings` has mode `gate`.
- V-10: An upheld major stays above the round bar and a dismissed one does not. | unit, default policy, round 1, major, confidence 0.9 | `Upheld_dispute_stays_above_the_round_bar` | `OpenStatuses` contains `Disputed` and not `Dismissed`; `IsBlocking` true then false.
- V-11: Changing `disputes.mode` is a lowered gate, and `ForRepo` overlays it. | unit, `ReviewPolicyLayering.Resolve` | `Changing_disputes_mode_is_a_lowered_gate` | `mayLowerGates: false` and `{ "disputes": { "mode": "model" } }` throws `ForbiddenException` containing `disputes.mode`; `ForRepo` returns `model` when the repo sets it and `gate` when the entry omits it.
- V-12: The fix check does not ask an unsettled dispute. | unit, existing verifier harness | `Unsettled_dispute_is_not_asked_and_posts_no_still_present` | no `fix_f1` question, no event on `F1`, `F2` is still asked.
- V-13: An upheld not-fixed reply does not say the author changed it. | unit, answer `not-fixed` at 0.91 | `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` | text contains `the dispute was upheld and the finding stands`, does not contain `after the author's change`, status stays `Disputed`.
- V-14: A summary-only settlement is one capped conversation comment. | unit, scripted host that can post, zero child processes | `Summary_only_settlement_is_one_capped_conversation_comment` | one comment, settlement event `Synced`, ordinary `Reply` stays `NotApplicable`, comment count 1.
- V-15: An unavailable conversation post stays pending. | unit, same host, `PostConversationCommentAsync` throws `CodeHostException` kind `Unavailable` | `Summary_settlement_stays_pending_when_the_post_is_unavailable` | event stays `Pending` and is not `Synced`.
- V-16: Sync opens one gate for a major that is already `Disputed`, and a second sync adds nothing. | integration, class factory, viewer `ops` | `Sync_opens_one_gate_for_a_disputed_major` | one gate, reason `F1`, status `Disputed`, second call still one gate, no new comment.
- V-17: A summary dispute ingested in that same sync opens the gate. | integration, empty thread list, comment `F1: by design.` | `Summary_dispute_in_the_same_sync_opens_the_gate` | finding becomes `Disputed` and one gate's reason is `F1`.
- V-18: `Approve` dismisses and leaves the run where it was. | integration, `POST /api/review-gates/{id}/decision` `{ decision: "Approve" }` | `Approve_dismisses_the_finding_and_the_run_stays_put` | 200, finding `Dismissed`, run status `AwaitingFixes`.
- V-19: `Close` upholds and leaves the run, including `BehindHeadSha`. | integration | `Close_upholds_and_the_run_stays_put` | 200, finding `Disputed` with the upheld marker, status `AwaitingFixes`, seeded `BehindHeadSha` unchanged.
- V-20: The author cannot decide the gate. | integration, header `X-Review-Viewer: author`, repo not in `AuthorMayDecideRepos` | `Author_cannot_decide_a_disputed_findings_gate` | 403, body contains `You are the author`, finding stays `Disputed`. Green on the current line because `CannotDecideReason` already returns that sentence. The red proof is R-20.
- V-21: A gate that becomes `Done` in the lock gap is refused. | integration, `BeforeDecideWriteLockAsync` saves `Done` in a second scope, then the test clears the seam | `Decided_gate_lost_under_the_run_lock_is_refused` | 409, body contains `review_gate_decided`, finding stays `Disputed`. Not a red witness: before S3 the same POST is 403.

### Guards the regression

- R-1: Default mode opens no gate. | `Major_dispute_opens_a_gate_and_stays_disputed` at `result.Opened.Count.ShouldBe(1)`.
- R-2: The author's reply sets `Dismissed`. | Same method, status is `Disputed`.
- R-3: The model dismisses a blocker. | `Blocker_and_bypass_are_gated_when_the_model_would_dismiss`, blocker status `Disputed`.
- R-4: The model dismisses a bypass finding. | Same method, bypass status `Disputed`.
- R-5: The reason is copied raw. | `Model_dismiss_quotes_the_capped_untrusted_reply`, text has the untrusted prefix and not the uncapped tail.
- R-6: Uphold sets `Dismissed`. | `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed`, status `Disputed`.
- R-7: A missing answer or a `dismiss` below 0.8 dismisses. | `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing`, status `Disputed`.
- R-8: The second apply adds a second gate. | Same method, one gate and one notice.
- R-9: `Approve` leaves the non-blocker `Disputed`. | `Approve_dismisses_and_clears_a_blocker_without_touching_run_state`, non-blocker `Dismissed`.
- R-10: `Approve` uses `Dismiss` on the blocker. | Same method, blocker action `NotABlocker`.
- R-11: `Close` dismisses. | `Close_upholds_without_a_dismissal`, status `Disputed` and no `Dismiss` event.
- R-12: The fix check asks an unsettled dispute. | `Unsettled_dispute_is_not_asked_and_posts_no_still_present`, no `fix_f1` and no event on `F1`.
- R-13: The upheld not-fixed reply still says `after the author's change`. | `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change`.
- R-14: The finish check notes an unsettled dispute. | `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check`, the unsettled finding has no event.
- R-15: A summary settlement is left `NotApplicable`. | `Summary_only_settlement_is_one_capped_conversation_comment`, the host recorded one comment.
- R-16: Every no-thread reply is posted. | Same method, the ordinary `Reply` stays `NotApplicable` and the comment count is 1.
- R-17: `SyncThreadsAsync` never calls `Apply`. | `Sync_opens_one_gate_for_a_disputed_major`, one gate.
- R-18: `DecideAsync` falls into the run switch. | `Approve_dismisses_the_finding_and_the_run_stays_put`, run status `AwaitingFixes`. `Close_upholds_and_the_run_stays_put` also goes red; it is the same defect.
- R-19: `AllowedDecisions` is still empty. | Same Approve method, `StatusCode` is 200.
- R-20: The new path does not refuse the author. | `Author_cannot_decide_a_disputed_findings_gate`, 403 and `You are the author`.
- R-21: `AnotherRound` is accepted. | `Approve_dismisses_and_clears_a_blocker_without_touching_run_state`, `AnotherRound` is refused.
- R-22: The locked re-read of a `Done` gate is gone. | `Decided_gate_lost_under_the_run_lock_is_refused`, 409 and `review_gate_decided`.
- R-23: An unknown mode is accepted, or the default is not `gate`. | `Unknown_dispute_mode_is_refused_and_the_default_is_gate`.
- R-24: A layer may change `disputes.mode` without admin. | `Changing_disputes_mode_is_a_lowered_gate`, `ForbiddenException` contains `disputes.mode`.
- R-25: `Disputed` is removed from `ReviewRoundsPolicy.OpenStatuses`. | `Upheld_dispute_stays_above_the_round_bar`, `IsBlocking` is true.
- R-26: `Dismissed` is added to `OpenStatuses`. | Same method, `IsBlocking` of the dismissed finding is false.
- R-27: An unavailable conversation post is marked `Synced`. | `Summary_settlement_stays_pending_when_the_post_is_unavailable`, status `Pending`.
- R-28: `FalsePositive` is stored as `AcceptedRisk`. | `Approve_dismisses_and_clears_a_blocker_without_touching_run_state`, category `FalsePositive`.
- R-29: A concede writes no learn signal. | `Model_dismiss_quotes_the_capped_untrusted_reply`, one signal, classifier `dispute-settlement`.
- R-30: `Apply` runs before the summary-reply ingest. | `Summary_dispute_in_the_same_sync_opens_the_gate`, one gate after the comment `F1: by design.`
- R-31: `ForRepo` ignores the repo's disputes mode. | `Changing_disputes_mode_is_a_lowered_gate`, `ForRepo` returns `model`.

### Guard inventory

- G-1: D-1, default mode opens one gate for an unsettled major. | PC-1
- G-2: D-1, the author's reply does not dismiss a major. | PC-2
- G-3: D-3, a blocker is not model-dismissed. | PC-3
- G-4: D-3, a bypass finding is not model-dismissed. | PC-4
- G-5: D-2 and D-8, the reply is `Untrusted` at 400 characters and the event stays within 2000 with the marker kept. | PC-5
- G-6: D-2, uphold leaves `Disputed` and writes no learn signal and no gate. | PC-6
- G-7: D-2, a missing answer, a dismiss below `DismissConfidence` 0.8, or a chain failure does not dismiss. | PC-7
- G-8: D-7, a second apply does not add a gate or a notice. | PC-8
- G-9: D-5, `Approve` dismisses a non-blocker. | PC-9
- G-10: D-5, `Approve` clears a blocker with `NotABlocker`. | PC-10
- G-11: D-4, `Close` does not dismiss. | PC-11
- G-12: D-6, the fix check skips `AwaitingSettlement`. | PC-12
- G-13: D-6, an upheld not-fixed reply does not say `after the author's change`. | PC-13
- G-14: D-6, the finish check skips `AwaitingSettlement`. | PC-14
- G-15: D-8, a summary settlement with the marker is one conversation comment and becomes `Synced`. | PC-15
- G-16: D-8, an ordinary no-thread `Reply` stays `NotApplicable`. | PC-16
- G-17: D-7, `SyncThreadsAsync` calls `Apply` for a finding that is already `Disputed`. | PC-17
- G-18: D-4, the early return keeps `run.Status` out of the CARD-2410 switch. | PC-18
- G-19: D-4, `AllowedDecisions` allows `Approve` and `Close`. | PC-19
- G-20: D-4, the author still cannot decide. | PC-20
- G-21: D-4, `AnotherRound` is refused. | PC-21
- G-22: D-7, a gate decided in the `BeforeDecideWriteLockAsync` gap is `review_gate_decided`. | PC-22
- G-23: D-1, unknown mode fails startup and the default is `gate`. | PC-23
- G-24: a layer that changes `disputes.mode` is `Loosen.AnyChange`. | PC-24
- G-25: D-6, `Disputed` stays in `ReviewRoundsPolicy.OpenStatuses`, so the round bar and the finish check still see an upheld major. | PC-25
- G-26: D-6, `Dismissed` stays outside `OpenStatuses`, so the bar, the finish check, and publish drop it. `ConcededDisputesAsync` then counts it. | PC-26
- G-27: D-7, an unavailable conversation post stays `Pending`. | PC-27
- G-28: D-5, `FalsePositive` is not rewritten to `AcceptedRisk`. | PC-28
- G-29: D-5, a concede writes one `reply-intent` signal, classifier `dispute-settlement`. | PC-29
- G-30: CARD-2412, `Apply` runs after `ReviewConversationReplies.ApplyAsync` in the same `SyncThreadsAsync`. | PC-30
- G-31: `ForRepo` overlays the repo disputes mode and leaves an unset repo at `gate`. | PC-31

Zero guards are unmapped. No guard maps to two PCs.

### Positive controls

Mutation runs these after the green rows, one method filter per cycle, then restores the file. A zero-test run or a build error is not red. Code does not run them. PC-25 and PC-26 edit `ReviewRoundsPolicy.cs` only for that cycle; the slice does not otherwise change that file.

- PC-1: break G-1 by making `Apply` open no gate in the default mode; expect `Major_dispute_opens_a_gate_and_stays_disputed` red at `result.Opened.Count.ShouldBe(1)` with actual 0.
- PC-2: break G-2 by setting `Dismissed` from the author's reply; expect the same method red at status `Disputed`.
- PC-3: break G-3 by putting the blocker in the model batch and dismissing it; expect `Blocker_and_bypass_are_gated_when_the_model_would_dismiss` red at the blocker's status `Disputed`.
- PC-4: break G-4 by dismissing the bypass finding from the model answer; expect the same method red at the bypass finding's status `Disputed`.
- PC-5: break G-5 by copying the reason raw, with no `Untrusted` call and no 400-character cap; expect `Model_dismiss_quotes_the_capped_untrusted_reply` red at the untrusted prefix and the absent uncapped tail.
- PC-6: break G-6 by setting `Dismissed` on `uphold`; expect `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` red at status `Disputed`.
- PC-7: break G-7 by dismissing on a missing answer or a `dismiss` below 0.8; expect `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` red at status `Disputed`.
- PC-8: break G-8 by ignoring the open gate and the marker on the second apply; expect the same method red at one gate and one notice, actual two.
- PC-9: break G-9 by leaving the non-blocker `Disputed` on `Approve`; expect `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` red at the non-blocker `Dismissed`.
- PC-10: break G-10 by using `Dismiss` on the blocker; expect the same method red at action `NotABlocker`.
- PC-11: break G-11 by dismissing on `Close`; expect `Close_upholds_without_a_dismissal` red at status `Disputed` and no `Dismiss` event.
- PC-12: break G-12 by not skipping `AwaitingSettlement` in `VerifyAsync`; expect `Unsettled_dispute_is_not_asked_and_posts_no_still_present` red at no event on `F1` and no `fix_f1`.
- PC-13: break G-13 by keeping `after the author's change` on the upheld not-fixed reply; expect `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` red at that phrase being absent and `the dispute was upheld` being present.
- PC-14: break G-14 by not skipping `AwaitingSettlement` in `CheckAsync`; expect `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` red at no event on the unsettled finding.
- PC-15: break G-15 by leaving a no-thread settlement event `NotApplicable`; expect `Summary_only_settlement_is_one_capped_conversation_comment` red at one recorded conversation comment.
- PC-16: break G-16 by posting every no-thread reply; expect the same method red at the ordinary `Reply` staying `NotApplicable` and the comment count 1.
- PC-17: break G-17 by not calling `Apply` from `SyncThreadsAsync`; expect `Sync_opens_one_gate_for_a_disputed_major` red at one gate, actual 0.
- PC-18: break G-18 by deleting the `DisputedFindings` return so the run switch runs; expect `Approve_dismisses_the_finding_and_the_run_stays_put` red at run status `AwaitingFixes`.
- PC-19: break G-19 by leaving `AllowedDecisions` empty for this kind; expect the same method red at `StatusCode.ShouldBe(HttpStatusCode.OK)` with actual 403.
- PC-20: break G-20 by not refusing the author inside `DecideDisputedFindingsAsync`; expect `Author_cannot_decide_a_disputed_findings_gate` red at 403 and `You are the author`.
- PC-21: break G-21 by accepting `AnotherRound`; expect `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` red at the `AnotherRound` refusal.
- PC-22: break G-22 by removing the locked `Done` re-read while still calling the seam; expect `Decided_gate_lost_under_the_run_lock_is_refused` red at 409 and `review_gate_decided`.
- PC-23: break G-23 by accepting an unknown mode, or by defaulting the mode to `model`; expect `Unknown_dispute_mode_is_refused_and_the_default_is_gate` red at the `Problems` path and mode `gate`.
- PC-24: break G-24 by removing the `disputes.mode` row from `ReviewPolicyLayering.Gates`; expect `Changing_disputes_mode_is_a_lowered_gate` red at `ForbiddenException` containing `disputes.mode`.
- PC-25: break G-25 by removing `Disputed` from `ReviewRoundsPolicy.OpenStatuses`; expect `Upheld_dispute_stays_above_the_round_bar` red at `IsBlocking` true.
- PC-26: break G-26 by adding `Dismissed` to `ReviewRoundsPolicy.OpenStatuses`; expect the same method red at `IsBlocking` false for the dismissed finding.
- PC-27: break G-27 by marking the settlement `Synced` when the conversation post throws `Unavailable`; expect `Summary_settlement_stays_pending_when_the_post_is_unavailable` red at `Pending`.
- PC-28: break G-28 by storing `FalsePositive` as `AcceptedRisk`; expect `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` red at category `FalsePositive`.
- PC-29: break G-29 by writing no learn signal on a model dismiss; expect `Model_dismiss_quotes_the_capped_untrusted_reply` red at one signal with classifier `dispute-settlement`.
- PC-30: break G-30 by calling `Apply` before the conversation-reply try; expect `Summary_dispute_in_the_same_sync_opens_the_gate` red at one gate, actual 0, while the finding is `Disputed`.
- PC-31: break G-31 by making `ForRepo` keep the instance mode; expect `Changing_disputes_mode_is_a_lowered_gate` red at `ForRepo` returning `model`.

### Out of scope

- GitHub #228: do not comment, label, or close it. No test posts to that issue.
- `/antiphon accept`, `/antiphon wontfix`, and a per-severity mode.
- A new workflow node, a migration, a client rebuild, and a session-runner restart. No `scripts/antiphon test-client` row.
- `CreateRunAsync`, `RefreshAsync`, `HoldBotRoundLimitHeadAsync`, `ReviewThreadSync.cs`, `ReviewConversationReplies.cs`, and `ReviewStateTemplate.cs`.
- The private `ReviewService.OpenStatuses` copy. The round bar and the finish check read `ReviewRoundsPolicy.OpenStatuses`, which V-10 reaches. S3 must not edit the private copy; there is no public oracle for it without a new seam.
- A concurrent double-`Approve` without the existing seam. V-21 binds that seam. A second process or a real GitHub post is not required.

### Existing tests affected

CARD-1782 categories: none. No migration, no public DTO or route shape change (`POST /api/review-gates/{id}/decision` stays `{ decision }`), no operation label, no remote script function, and no statement budget.

The closed rows run these classes whole: new `ReviewDisputeSettlementTests`, existing `ReviewFixVerifierTests` (22 executed results today, plus 2), existing `ReviewFindingSyncUnitTests` (2 `[Test]` methods today, plus 2), and new `ReviewDisputeGateApiTests`. `ReviewPolicyLayeringTests` is not edited; V-11 calls `Resolve` from the new class.

### Checkpoints

One table. No red row: a checkpoint `Expect` cannot record an expected failure. The two witnesses are unlisted `scripts/antiphon build-slot` runs on native `bin/` and `obj/`, with no `-o`, `--output`, or `OutputPath`. Each reports its reason. A build failure, a throw before the assertion, or zero tests is not red.

S1, after the stub commit, one method:

`scripts/antiphon build-slot --label c2413-red -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewDisputeSettlementTests/Major_dispute_opens_a_gate_and_stays_disputed'`

Expect 1 executed, 1 failed, 0 skipped. The failure is `result.Opened.Count.ShouldBe(1)` with actual 0. Reason: `red witness before the fix`.

Before the `DecideAsync` edit, after `ReviewDisputeGateApiTests` compiles:

`scripts/antiphon build-slot --label c2413-red-gate -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewDisputeGateApiTests/Approve_dismisses_the_finding_and_the_run_stays_put'`

Expect 1 executed, 1 failed, 0 skipped, at `StatusCode.ShouldBe(HttpStatusCode.OK)` with actual 403. Reason: `a DisputedFindings gate cannot be decided yet`. Exit 4 means that witness did not run.

The three unit classes are `[Category("Unit")]`. `ReviewDisputeGateApiTests` is `[Category("Integration")]`. None is Slow. No `[Timeout]`. No `[Arguments]` on a new method. The two new verifier methods are not parameterized, so they add two executed results to the 22 the class already runs (19 `[Test]` methods, three of them with two `[Arguments]`). Counted at this base: `ReviewFixVerifierTests` has those 19 methods and no other data rows; `ReviewFindingSyncUnitTests` has 2 `[Test]` methods. `ReviewDisputeSettlementTests*` does not match `ReviewDisputeGateApiTests`. `ReviewFixVerifierTests*` and `ReviewFindingSyncUnitTests*` have no longer class name in `Antiphon.Tests.Review`. The class OR is one namespace segment plus one parenthesized class segment, which is the importer's five-segment shape. There is no client row: no client file changes, so `scripts/antiphon test-client` is not in this table.

CP-2 does not reuse CP-1. The importer refuses a reused build when `After` differs, and the S2 binary does not contain the S3 `ReviewService` edit. Each row has its own fresh `bin-` directory. Neither name contains `ref` or `runtimes`. Platform is Any. Linux and Windows share both estimates. No `EstimatedMinutesWindows` column. No `totalTimeoutMinutes` line. The derived allowance is `max(30, 2*32+10)` = 74 minutes. CP-1's derived row timeout is `max(15, 3*12)` = 36 minutes. CP-2's is `max(15, 3*20)` = 60 minutes, which passes the importer and prints the 45-minute advisory because the row is one factory class plus its own compile and cannot be split off that compile.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2413-units/` | dispute-settlement | `/*/Antiphon.Tests.Review/(ReviewDisputeSettlementTests*)\|(ReviewFixVerifierTests*)\|(ReviewFindingSyncUnitTests*)/*` | V-1..V-15, R-1..R-16, R-21, R-23..R-29, R-31 | all listed, 0 failed | 39 | 12 |
| CP-2 | S3 | `tests/Antiphon.Tests -> bin-c2413-gate/` | dispute-gate | `/*/Antiphon.Tests.Review/ReviewDisputeGateApiTests/*` | V-16..V-21, R-17..R-20, R-22, R-30 | all listed, 0 failed | 6 | 20 |

CP-1 `Min` is 11 settlement methods + 24 verifier results + 4 finding-sync methods. CP-2 `Min` is the six gate methods. Each row writes a fresh results directory. Head mode, `--expected-source-sha` the committed HEAD. Both estimates are provisional under R5: there is no measured p95. The green receipt replaces the figure. Slot wait is outside both figures. A case phase over 30 seconds is a defect.

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2413-units/ --filter '/*/Antiphon.Tests.Review/(ReviewDisputeSettlementTests*)|(ReviewFixVerifierTests*)|(ReviewFindingSyncUnitTests*)/*' --expect ReviewDisputeSettlementTests,ReviewFixVerifierTests,ReviewFindingSyncUnitTests --min-executed 39 --results-root .antiphon/c2413-checkpoints/cp1 --expected-source-sha "$(git rev-parse HEAD)"
scripts/antiphon checkpoints row --name CP-2 --project tests/Antiphon.Tests --output-path bin-c2413-gate/ --filter '/*/Antiphon.Tests.Review/ReviewDisputeGateApiTests/*' --expect ReviewDisputeGateApiTests --min-executed 6 --results-root .antiphon/c2413-checkpoints/cp2 --expected-source-sha "$(git rev-parse HEAD)"
```

### Cost

- Ordinary V/R floor (Code) = 12 + 20 = **32 minutes estimated**, provisional. CP-1 is one cold `tests/Antiphon.Tests` compile plus the unit classes. CP-2 is a second compile of the S3 source plus the shared web factory and six cases. Slot wait is outside both figures. A case phase over 30 seconds is a defect.
- Unlisted red witnesses, outside the floor: the unit method, provisional 12 minutes (native compile plus one method); the gate method, provisional 12 minutes when it rebuilds. Neither is a checkpoint row.
- PC floor (Mutation) = **148 minutes estimated**, unmeasured. Twenty-five unit controls (PC-1 through PC-16, PC-21, PC-23 through PC-29, and PC-31), each a red side and a green side at about 2 minutes of incremental build, are 100 minutes. Six gate controls (PC-17, PC-18, PC-19, PC-20, PC-22, PC-30) at about 4 minutes a side are 48 minutes. Code does not pay this floor. Code pays the 32 minute ordinary floor. The combined total is 180 minutes estimated.
- Authoring on top of the floor is about 80 minutes. `--expect-about` for the Code dispatch is 112 minutes.
- Reusing CP-1's build for CP-2 would save one cold compile, about 8 minutes unmeasured, and the importer refuses it because `After` differs. That binary also lacks the S3 edit, so the saved figure is zero.
- R10: every new unit test starts zero child processes (in-memory findings, a fake decision delegate, or a scripted host). The integration class starts zero git, dotnet, or CLI children per test; one in-process web factory and the scripted code host are shared for the class. No seam is missing: the lock gap uses the existing `BeforeDecideWriteLockAsync` seam. No budget gap sends this back to plan.

## Mutation pack

Method-scoped, after the green rows. The compiling defects and the red assertions are `### Positive controls` (PC-1 through PC-31). This table is only the filter for each cycle. Code does not run them. Restore every defect before the next cycle. One `--treenode-filter` per cycle. A zero-test run or a build error is not red.

| PC | Filter |
|---|---|
| PC-1, PC-2 | `/*/*/ReviewDisputeSettlementTests/Major_dispute_opens_a_gate_and_stays_disputed` |
| PC-3, PC-4 | `/*/*/ReviewDisputeSettlementTests/Blocker_and_bypass_are_gated_when_the_model_would_dismiss` |
| PC-5, PC-29 | `/*/*/ReviewDisputeSettlementTests/Model_dismiss_quotes_the_capped_untrusted_reply` |
| PC-6 | `/*/*/ReviewDisputeSettlementTests/Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` |
| PC-7, PC-8 | `/*/*/ReviewDisputeSettlementTests/A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` |
| PC-9, PC-10, PC-21, PC-28 | `/*/*/ReviewDisputeSettlementTests/Approve_dismisses_and_clears_a_blocker_without_touching_run_state` |
| PC-11 | `/*/*/ReviewDisputeSettlementTests/Close_upholds_without_a_dismissal` |
| PC-12 | `/*/*/ReviewFixVerifierTests/Unsettled_dispute_is_not_asked_and_posts_no_still_present` |
| PC-13 | `/*/*/ReviewFixVerifierTests/Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` |
| PC-14 | `/*/*/ReviewDisputeSettlementTests/Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` |
| PC-15, PC-16 | `/*/*/ReviewFindingSyncUnitTests/Summary_only_settlement_is_one_capped_conversation_comment` |
| PC-17 | `/*/*/ReviewDisputeGateApiTests/Sync_opens_one_gate_for_a_disputed_major` |
| PC-18, PC-19 | `/*/*/ReviewDisputeGateApiTests/Approve_dismisses_the_finding_and_the_run_stays_put` |
| PC-20 | `/*/*/ReviewDisputeGateApiTests/Author_cannot_decide_a_disputed_findings_gate` |
| PC-22 | `/*/*/ReviewDisputeGateApiTests/Decided_gate_lost_under_the_run_lock_is_refused` |
| PC-23 | `/*/*/ReviewDisputeSettlementTests/Unknown_dispute_mode_is_refused_and_the_default_is_gate` |
| PC-24, PC-31 | `/*/*/ReviewDisputeSettlementTests/Changing_disputes_mode_is_a_lowered_gate` |
| PC-25, PC-26 | `/*/*/ReviewDisputeSettlementTests/Upheld_dispute_stays_above_the_round_bar` |
| PC-27 | `/*/*/ReviewFindingSyncUnitTests/Summary_settlement_stays_pending_when_the_post_is_unavailable` |
| PC-30 | `/*/*/ReviewDisputeGateApiTests/Summary_dispute_in_the_same_sync_opens_the_gate` |

## Out of scope

- `/antiphon accept` and `/antiphon wontfix` on a PR comment. The gate decision API is the human settler. `ReviewPoller` stays command-only.
- A per-severity mode. D-1 is one mode.
- The `clearBlocker` trust TODO in `ReviewService.Apply`.
- `ReviewThreadSync.cs` and `ReviewConversationReplies.cs`. They keep recording `Dispute` as `Disputed`.
- `RefreshAsync`, `CreateRunAsync` (layer selection and workflow overlay), `HoldBotRoundLimitHeadAsync`, `ReviewStateTemplate.cs`, and `ReviewSelectionSteps.cs`.
- A new workflow node, a migration, a client rebuild, and a session-runner restart.

## Restart and migration

No migration and no new column. No client rebuild and no session-runner restart. The review engine runs in the server process. Landing this on master does not load it. The next server process that starts on the commit is the activation. No fleet host is pinned.

A crash before `SaveChanges` leaves no gate and no event; the next sync runs `Apply` again. A crash after save leaves `Pending` events; finding sync posts each once. A second decision on a `Done` gate is `review_gate_decided`.

## Overlap

CARD-2410 has landed on this base (`645a90c720`, `db2feae5c9`, `4e3bfb2e7b`), including `DecideAsync`'s head-moved checks and `HoldBotRoundLimitHeadAsync`. This slice edits `DecideAsync` only as the early return and the new method, and it edits `AllowedDecisions` and `SyncThreadsAsync`. Those three are S3, after every other file. It does not edit `RefreshAsync` or `HoldBotRoundLimitHeadAsync`.

CARD-2164's repair object `1b34b069` is not in this clone. The overlay surface here is `CreateRunAsync` from the `LayerSelection` check at `ReviewService.cs:286` through the overlay stack at `:386`. This slice does not edit `CreateRunAsync`.

CARD-2412 landed the summary-reply ingest inside `SyncThreadsAsync` (`:2054-2072`) and `ReviewConversationReplies` on this base. S3 calls `Apply` after that try and does not edit `ReviewConversationReplies`. V-17 is that ordering.
