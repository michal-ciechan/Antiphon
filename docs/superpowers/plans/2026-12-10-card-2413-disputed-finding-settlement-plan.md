# CARD-2413 · Settle a Disputed finding

GitHub [#228](https://github.com/michal-ciechan/Antiphon/issues/228) is read-only: do not comment, label, or close it. Inspected this checkout at `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`, which is `origin/master` and includes `041ffe85d` (CARD-2412). A Disputed finding is still never settled. This plan does not add a session that waits for input.

`git log -S Disputed` on `ReviewService`, `ReviewFixVerifier`, `ReviewThreadSync`, and `ReviewRoundsPolicy` shows the status being recorded and treated as open. Nothing on master concedes it, upholds it, or opens a `DisputedFindings` gate. `ReviewDecideSteps.GateKindOf` (`server/Application/Review/Execution/ReviewDecideSteps.cs:491-494`) only names `MergeGate`, `ApprovalGate`, or `ReviewGate`.

## Ground truth

| What the card assumes | What `041ffe85` does |
|---|---|
| A dispute is recorded and then never settled. | `ReviewThreadSync.Apply` (`server/Application/Review/ReviewThreadSync.cs:94-97`) sets `Disputed` on a `Dispute` action while the finding is `Open` or `WillFix`. The comment at `:71-73` says a claim never closes a finding. `ReviewConversationReplies` (`server/Application/Review/ReviewConversationReplies.cs:221`) copies that assignment for a PR comment. |
| The finding keeps blocking. | `ReviewRoundsPolicy.OpenStatuses` (`server/Application/Review/ReviewRoundsPolicy.cs:56-57`) includes `Disputed`. `IsBlocking` (`:178-188`) returns false only when the status is outside that list. `ReviewService` has the same three statuses at `:81`. |
| The fix check replies "Still present … after the author's change". | `ReviewFixVerifier` asks every open finding, including `Disputed` (`server/Application/Review/ReviewFixVerifier.cs:205-207`), the question tells the model not to rely on replies (`:366-367`), and a not-fixed answer posts `Still present at {head} after the author's change` (`:871-873`). |
| Reconcile can say the same thing in another sentence. | `ReviewFinishCheck.CheckAsync` (`server/Application/Review/ReviewFinishCheck.cs:59-104`) walks the same open statuses and, when `replyStillPresent` is set, posts `Still present in {head} at {path}:{line}`. |
| The only ways out are resolving the thread, or dismissing in the UI or API. | A resolved thread sets a non-blocker to `Accepted` (`ReviewThreadSync.cs:256-284`). A blocker stays open. `ReviewService.Apply` (`ReviewService.cs:2453-2488`) dismisses on `Dismiss` or `NotABlocker`. Neither runs because a reply was classified `Dispute`. |
| No server code adjudicates, and no step creates a `DisputedFindings` gate. | The kind exists (`server/Domain/Enums/ReviewEngineEnums.cs:178`) and has a title (`server/Application/Review/ReviewDtos.cs:134`). `AllowedDecisions` (`ReviewService.cs:2874-2881`) returns an empty list for that kind, so `CannotDecideReason` (`:2894-2903`) answers "This gate's decisions are not supported yet". `DecideAsync` (`:2690-2776`) would also move the run: `Close` sets `ReviewRunStatus.Closed`. |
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

Add `tests/Antiphon.Tests/Review/ReviewDisputeSettlementTests.cs` with only `Major_dispute_opens_a_gate_and_stays_disputed`, and a compiling stub: `Apply` returns no gate and no events, `Decide` returns the findings unchanged, `AwaitingSettlement` returns false. The other eight methods in the roster are added in S2, with the production code. Commit the witness and run it once. Do not land this commit by itself.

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
| `tests/Antiphon.Tests/Review/ReviewFindingSyncUnitTests.cs` | `Summary_only_settlement_is_one_capped_conversation_comment` | A scripted host that can post a conversation comment. |

Do not edit `ReviewThreadSync.cs`, `ReviewConversationReplies.cs`, `ReviewStateTemplate.cs`, `ReviewSelectionSteps.cs`, `ReviewRoundsPolicy.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, or `HostStats*`. Do not edit `CreateRunAsync`.

Roster in `ReviewDisputeSettlementTests`, each one `[Test]`, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Major_dispute_opens_a_gate_and_stays_disputed` | The red witness. |
| `Blocker_and_bypass_are_gated_when_the_model_would_dismiss` | Mode `model`. The model would answer `dismiss` at 0.95. A blocker and a bypass finding stay `Disputed`, a gate is opened, and neither key is a model question. |
| `Model_dismiss_quotes_the_capped_untrusted_reply` | Mode `model`. A major, answer `dismiss` at 0.91. Status `Dismissed`, action `Dismiss`, category `ByDesign`, one learn signal, classifier `dispute-settlement`, text contains `Untrusted data (JSON string):` and `(dispute settlement F1 dismissed)`, text does not contain the uncapped tail, length at most 2000. The question's options are only `dismiss` and `uphold`. |
| `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` | Answer `uphold` at 0.4. Status stays `Disputed`, action `Reply`, marker `(dispute settlement F1 upheld)`, no learn signal, no gate. |
| `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` | A missing answer, a `dismiss` at 0.79, and a chain exception each leave the finding `Disputed` and open one gate. Applying the gate result again leaves one gate and one notice event. |
| `Approve_dismisses_and_clears_a_blocker_without_touching_run_state` | `Decide` `Approve`: the non-blocker is `Dismiss` / `Dismissed`, the blocker is `NotABlocker` / `Dismissed` with `AcceptedRisk` when the intent is not `FalsePositive` or `ByDesign`. The result carries no run-status change. `AnotherRound` is refused. |
| `Close_upholds_without_a_dismissal` | `Decide` `Close`: each key stays `Disputed`, marker `upheld`, no `Dismiss` event. |
| `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` | `ReviewFinishCheck.CheckAsync` with `replyStillPresent` true and the anchor still in the file. An unsettled dispute adds no event. An upheld dispute may add `Still present in`. |
| `Unknown_dispute_mode_is_refused_and_the_default_is_gate` | `Problems` names `Review:Policy:Disputes:Mode`. A new `ReviewPolicySettings` has mode `gate`. |

`ReviewFixVerifierTests` gains two `[Test]` methods, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Unsettled_dispute_is_not_asked_and_posts_no_still_present` | The harness of `Confident_verdicts_fix_keep_open_or_outdate_findings_and_leave_untouched_ones_alone`, with `F1` status `Disputed` and no upheld marker, and an ordinary open `F2` on the same changed file. No `fix_f1` question. No event on `F1`. `F2` is still asked. |
| `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` | The same shape, `F1` upheld, model answers `not-fixed` at 0.91. The reply contains `the dispute was upheld and the finding stands` and does not contain `after the author's change`. Status stays `Disputed`. |

`Summary_only_settlement_is_one_capped_conversation_comment` puts two pending events on findings with no `ExternalCommentId`: one settlement marker, one ordinary `Reply`. The host records one conversation comment, the settlement text, and that event becomes `Synced`. The ordinary event stays `NotApplicable`.

### S3 — ReviewService, last

Do this slice after S2, and after CARD-2410 task `0c0ce7c1` if that task has not landed. It is the only edit to `ReviewService`.

| Method | Change |
|---|---|
| `SyncThreadsAsync` | After the conversation-reply try/catch (`ReviewService.cs:2015-2033`) and before the return at `:2035`, call `Apply` on the findings just loaded. A null policy member means the default mode. |
| `AllowedDecisions` | `DisputedFindings` allows `Approve` and `Close` only. |
| `DecideAsync` | Immediately after the learn-proposal return (`:2693-2694`), a `DisputedFindings` gate returns `DecideDisputedFindingsAsync` and does not enter the transition switch. |
| `DecideDisputedFindingsAsync` | New. Load the run and its disputed findings, refuse the author and `AnotherRound`, apply `Decide`, save under `LockRunWriteAsync`, publish, return the run. Do not call `PostGateDecisionAsync`. Do not assign `run.Status`. |

Do not edit `RefreshAsync`, `CreateRunAsync`, or `HoldBotRoundLimitHeadAsync`. The last of those is not on master at `041ffe85`; do not add it. If CARD-2410 lands a new body for `DecideAsync` first, replay only the early return onto that body.

`tests/Antiphon.Tests/Review/ReviewDisputeGateApiTests.cs` is Integration, `[NotInParallel("c2413-dispute-gate")]`, `[ParallelLimiter<ProcessSpawnLimit>]`, one class factory of the same kind as `ReviewConversationReplySyncTests.Factory`. The viewer is `ops`. The inserted run's author is `author`, status `AwaitingFixes`. Three `[Test]` methods, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Sync_opens_one_gate_for_a_disputed_major` | `SyncThreadsAsync` on that run, thread list empty, no new comment. One `DisputedFindings` gate, reason `F1`, status still `Disputed`. A second call leaves one gate. |
| `Approve_dismisses_the_finding_and_the_run_stays_put` | `POST /api/review-gates/{id}/decision` with `{ decision: "Approve" }` returns 200. The finding is `Dismissed`. The run status is still `AwaitingFixes`. |
| `Close_upholds_and_the_run_stays_put` | The same call with `Close` returns 200. The finding stays `Disputed` and has the upheld marker. The run status is still `AwaitingFixes`. |

Commit this class before the `DecideAsync` edit. Run `Approve_dismisses_the_finding_and_the_run_stays_put` once, unlisted. It fails at `StatusCode.ShouldBe(HttpStatusCode.OK)` with actual 403, because `AllowedDecisions` is empty. Reason: "a DisputedFindings gate cannot be decided yet". A throw before that assertion, or zero executed tests, is not this witness.

## Performance budget

`ReviewDisputeSettlementTests` matches `ReviewReplyIntentsTests`: in-memory findings, a fake decision delegate, no database, no code host, no clock wait, and no process start. `ReviewFixVerifierTests` is the same shape (scripted host, scripted model). `ReviewFindingSyncUnitTests` is an in-memory store. There is no measured p95 for these classes. The 12-minute row estimate is provisional (test-performance standard R5). It covers one `tests/Antiphon.Tests` compile plus the three classes. The case phase budget is 30 seconds. A case phase over 30 seconds is a defect, not a reason to raise the estimate. Do not add a `[Timeout]`.

No fixture is shared or started for the unit row. Phases that do not exist (container, migration, HTTP, CLI) stay absent, not zero. The checkpoint TRX and the row's phase lines are the recording. Slot wait is unknown until the row runs and is reported separately from the case phase. The integration class uses one shared web-factory fixture per run.

The production work adds one decision call only when Mode is `model`, on the sync that already classifies replies, and one gate row in the default mode. The unit tests do not call a code host except the two verifier methods and the one finding-sync method, which use the fakes those classes already have.

Category is server. No new project. The row is under 30 minutes, so it does not need a Debug task. The green CP-1 receipt replaces this provisional estimate. If that receipt's case-phase p95 is over 15 seconds, file a follow-up rather than widening the row. CP-2 is the factory row. Its 12 minutes are provisional in the same way. Its case phase has the same 30-second defect line. Host startup is fixture time, not case time.

## Checkpoints

One table. No red row: a checkpoint `Expect` cannot record an expected failure. The two witnesses are unlisted `scripts/antiphon build-slot` runs on native `bin/` and `obj/`, with no `-o`, `--output`, or `OutputPath`. Each reports its reason. A build failure, a throw before the assertion, or zero tests is not red.

S1, after the stub commit, one method:

`scripts/antiphon build-slot --label c2413-red -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewDisputeSettlementTests/Major_dispute_opens_a_gate_and_stays_disputed'`

Expect 1 executed, 1 failed, 0 skipped. The failure is `result.Opened.Count.ShouldBe(1)` with actual 0. Reason: `red witness before the fix`.

Before the `DecideAsync` edit, after `ReviewDisputeGateApiTests` compiles:

`scripts/antiphon build-slot --label c2413-red-gate -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewDisputeGateApiTests/Approve_dismisses_the_finding_and_the_run_stays_put'`

Expect 1 executed, 1 failed, 0 skipped, at `StatusCode.ShouldBe(HttpStatusCode.OK)` with actual 403. Reason: `a DisputedFindings gate cannot be decided yet`. Exit 4 means that witness did not run.

The three unit classes are `[Category("Unit")]`. `ReviewDisputeGateApiTests` is `[Category("Integration")]`. None is Slow. No `[Timeout]`. No `[Arguments]` on a new method. The two new verifier methods are not parameterized, so they add two executed results to the 22 the class already runs (19 `[Test]` methods, three of them with two `[Arguments]`). `bin-c2413-disputes/` has no `ref` and no `runtimes` substring. Platform is Any. Linux and Windows share both estimates. No `EstimatedMinutesWindows` column. No `totalTimeoutMinutes` line: the derived allowance is `max(30, 2*24+10)` = 58 minutes. Each row's derived timeout is `max(15, 3*12)` = 36 minutes.

`ReviewDisputeSettlementTests*` does not match `ReviewDisputeGateApiTests`. `ReviewFixVerifierTests*` and `ReviewFindingSyncUnitTests*` have no longer class name in `Antiphon.Tests.Review`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2413-disputes/` | dispute-settlement | `/*/Antiphon.Tests.Review/(ReviewDisputeSettlementTests*)\|(ReviewFixVerifierTests*)\|(ReviewFindingSyncUnitTests*)/*` | S2 roster, both new verifier methods, the finding-sync class | all listed, 0 failed | 36 | 12 |
| CP-2 | S3 | `CP-1 (-NoBuild)` | dispute-gate | `/*/Antiphon.Tests.Review/ReviewDisputeGateApiTests/*` | the three gate methods | all listed, 0 failed | 3 | 12 |

CP-1 `Min` is 9 settlement methods + 24 verifier results + 3 finding-sync methods. CP-2 `Min` is the three gate methods. CP-2 reuses `bin-c2413-disputes/` and writes a fresh results directory. Head mode, `--expected-source-sha` the committed HEAD.

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2413-disputes/ --filter '/*/Antiphon.Tests.Review/(ReviewDisputeSettlementTests*)|(ReviewFixVerifierTests*)|(ReviewFindingSyncUnitTests*)/*' --expect ReviewDisputeSettlementTests,ReviewFixVerifierTests,ReviewFindingSyncUnitTests --min-executed 36 --results-root .antiphon/c2413-checkpoints/cp1 --expected-source-sha "$(git rev-parse HEAD)"
scripts/antiphon checkpoints row --name CP-2 --project tests/Antiphon.Tests --output-path bin-c2413-disputes/ --filter '/*/Antiphon.Tests.Review/ReviewDisputeGateApiTests/*' --expect ReviewDisputeGateApiTests --min-executed 3 --no-build --results-root .antiphon/c2413-checkpoints/cp2 --expected-source-sha "$(git rev-parse HEAD)"
```

## Cost

- Ordinary V/R floor (Code) = 12 + 12 = **24 minutes estimated**. CP-1 is one cold `tests/Antiphon.Tests` compile plus the unit classes. CP-2 reuses that build. Its 12 minutes are the shared web-factory start plus three cases, provisional under R5. Slot wait is outside both figures. A case phase over 30 seconds is a defect.
- Unlisted red witnesses, outside the floor: the unit method, provisional 12 minutes (native compile plus one method); the gate method, provisional 12 minutes when it rebuilds. Neither is a checkpoint row.
- PC floor (Mutation) = **88 minutes estimated**, unmeasured. Sixteen unit controls, each a red side and a green side at about 2 minutes of incremental build, are 64 minutes. Three gate controls (PC-17 through PC-19) at about 4 minutes a side are 24 minutes. Code does not pay this floor. Code pays the 24 minute ordinary floor. The combined total is 112 minutes estimated.
- Authoring on top of the floor is about 70 minutes. `--expect-about` for the Code dispatch is 94 minutes.
- CP-2's reused build saves a second cold compile of `tests/Antiphon.Tests`, about 8 minutes unmeasured. The saved figure is that 8.

## Mutation pack

Method-scoped, after the green rows. Code does not run them. Restore every defect before the next cycle. One `--treenode-filter` per cycle. A zero-test run or a build error is not red.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | D-1. `Apply` opens no gate in the default mode. | `Major_dispute_opens_a_gate_and_stays_disputed`. `result.Opened.Count.ShouldBe(1)` actual 0. |
| PC-2 | D-1. `Apply` sets `Dismissed` from the author's reply. | Same method. `finding.Status.ShouldBe(ReviewFindingStatus.Disputed)` actual `Dismissed`. |
| PC-3 | D-3. A blocker is included in the model batch and dismissed. | `Blocker_and_bypass_are_gated_when_the_model_would_dismiss`. The blocker's status is `Disputed`. |
| PC-4 | D-3. A bypass finding is dismissed by the model. | Same method. The bypass finding's status is `Disputed`. |
| PC-5 | D-2. The reason is copied raw, with no `Untrusted` call and no 400-character cap. | `Model_dismiss_quotes_the_capped_untrusted_reply`. The text contains `Untrusted data (JSON string):` and does not contain the uncapped tail. |
| PC-6 | D-2. `uphold` sets `Dismissed`. | `Model_uphold_marks_the_finding_settled_and_leaves_it_disputed`. Status is `Disputed`. |
| PC-7 | D-2. A missing answer or a `dismiss` below `0.8` dismisses. | `A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing`. Status stays `Disputed`. |
| PC-8 | D-7. The second apply ignores the open gate and the marker. | Same method. One gate and one notice after the second apply; actual is two. |
| PC-9 | D-5. `Approve` leaves the non-blocker `Disputed`. | `Approve_dismisses_and_clears_a_blocker_without_touching_run_state`. The non-blocker is `Dismissed`. |
| PC-10 | D-5. `Approve` uses `Dismiss` on the blocker. | Same method. The blocker's action is `NotABlocker`. |
| PC-11 | D-4. `Close` dismisses. | `Close_upholds_without_a_dismissal`. Status stays `Disputed` and there is no `Dismiss` event. |
| PC-12 | D-6. `VerifyAsync` does not skip `AwaitingSettlement`. | `Unsettled_dispute_is_not_asked_and_posts_no_still_present`. No event on `F1`, and no `fix_f1` question. |
| PC-13 | D-6. The upheld not-fixed reply keeps "after the author's change". | `Upheld_dispute_not_fixed_does_not_say_after_the_authors_change`. The text does not contain that phrase and does contain `the dispute was upheld`. |
| PC-14 | D-6. `CheckAsync` does not skip `AwaitingSettlement`. | `Unsettled_dispute_gets_no_still_present_note_from_the_finish_check`. The unsettled finding has no event. |
| PC-15 | D-8. A settlement event with no thread is left `NotApplicable`. | `Summary_only_settlement_is_one_capped_conversation_comment`. The host recorded one conversation comment. |
| PC-16 | D-8. Every no-thread reply is posted as a conversation comment. | Same method. The ordinary `Reply` stays `NotApplicable` and the comment count is 1. |
| PC-17 | D-7. `SyncThreadsAsync` does not call `Apply`. | `Sync_opens_one_gate_for_a_disputed_major`. One gate; actual 0. |
| PC-18 | D-4. `DecideAsync` has no `DisputedFindings` return, so the run switch runs. | `Approve_dismisses_the_finding_and_the_run_stays_put`. The run status is `AwaitingFixes`. |
| PC-19 | D-4. `AllowedDecisions` still returns an empty list for this kind. | Same method. `StatusCode.ShouldBe(HttpStatusCode.OK)` actual 403. |

| PC | Filter |
|---|---|
| PC-1, PC-2 | `/*/*/ReviewDisputeSettlementTests/Major_dispute_opens_a_gate_and_stays_disputed` |
| PC-3, PC-4 | `/*/*/ReviewDisputeSettlementTests/Blocker_and_bypass_are_gated_when_the_model_would_dismiss` |
| PC-5 | `/*/*/ReviewDisputeSettlementTests/Model_dismiss_quotes_the_capped_untrusted_reply` |
| PC-6 | `/*/*/ReviewDisputeSettlementTests/Model_uphold_marks_the_finding_settled_and_leaves_it_disputed` |
| PC-7, PC-8 | `/*/*/ReviewDisputeSettlementTests/A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing` |
| PC-9, PC-10 | `/*/*/ReviewDisputeSettlementTests/Approve_dismisses_and_clears_a_blocker_without_touching_run_state` |
| PC-11 | `/*/*/ReviewDisputeSettlementTests/Close_upholds_without_a_dismissal` |
| PC-12 | `/*/*/ReviewFixVerifierTests/Unsettled_dispute_is_not_asked_and_posts_no_still_present` |
| PC-13 | `/*/*/ReviewFixVerifierTests/Upheld_dispute_not_fixed_does_not_say_after_the_authors_change` |
| PC-14 | `/*/*/ReviewDisputeSettlementTests/Unsettled_dispute_gets_no_still_present_note_from_the_finish_check` |
| PC-15, PC-16 | `/*/*/ReviewFindingSyncUnitTests/Summary_only_settlement_is_one_capped_conversation_comment` |
| PC-17 | `/*/*/ReviewDisputeGateApiTests/Sync_opens_one_gate_for_a_disputed_major` |
| PC-18, PC-19 | `/*/*/ReviewDisputeGateApiTests/Approve_dismisses_the_finding_and_the_run_stays_put` |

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

CARD-2410 task `0c0ce7c1` edits `ReviewService.DecideAsync`, `RefreshAsync`, and `HoldBotRoundLimitHeadAsync`. This slice edits `DecideAsync` only as the early return and the new method, and it edits `AllowedDecisions` and `SyncThreadsAsync`. Those three are S3, after every other file. It does not edit `RefreshAsync` or `HoldBotRoundLimitHeadAsync`.

CARD-2164 edits `CreateRunAsync`'s layer and overlay block (`ReviewService.cs` from the `LayerSelection` check through the overlay stack, about `:284-382`). This slice does not edit `CreateRunAsync`.

CARD-2412 landed `SyncThreadsAsync` and `ReviewConversationReplies` on this base. S3 adds one call at the end of `SyncThreadsAsync` and does not edit `ReviewConversationReplies`.
