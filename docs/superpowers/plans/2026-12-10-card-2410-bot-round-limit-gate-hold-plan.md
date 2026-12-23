# CARD-2410 — a push must not close the bot-round-limit human-review gate

Plan date: 2026-12-10. Card CARD-2410 (Antiphon board `99d82420-2ef6-4345-b600-2e77c8c6b6de`, GitHub #231). Stage: TestDesign. The closed checkpoint table in the verification section is the one Code runs.

Read on `origin/master` `9c870a16acf9dbb41c32d95253d597012ca2b03f` (this branch's base; `git fetch origin master` matched that tip). The behaviour the card names is still there. Not already fixed. Do not close the card.

No input-waiting session is added or changed. With parking disabled there is no automatic release deadline (CARD-1083). Nothing here changes what releases a session.

Not structural. No new project, no layer crossing, no new route, DTO, setting, or column. The change stays inside `ReviewService` in the application layer. `docs/architecture-principles.md` does not add a boundary for this.

`GET /api/runner-defaults` and `GET /api/session-runners` were not readable from this mirror (`localhost:17202` refused the connection). Checkpoints name lane Any. Omit `--runner` and `--platform`.

## Overlap

CARD-2411, CARD-2412, and CARD-2413 are planned in parallel and may touch finding, gate, and fix-check code. This slice edits only:

| File | Methods |
|---|---|
| `server/Application/Review/ReviewService.cs` | `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`. New private `IsBotRoundLimitHold` and `HoldBotRoundLimitHeadAsync`. |
| `docs/features/012-review-engine/design.md` | The rounds-and-counter paragraph only (about line 979). |
| `docs/features/012-review-engine/test-backlog-api.md` | The X-8 cell only. |
| `tests/Antiphon.Tests/Review/ReviewBotRoundLimitGateHoldTests.cs` | New class. The seven methods are listed under S1. S2 adds one equality that binds `BotRoundLimitHoldDescription` to the S1 literal. |

`SupersedeGatesAsync` stays as it is. Merged, closed, and every gate that is not the hold still go through it.

Do not edit `ReviewDecideSteps` (`RouteAsync`, `NeedsHumanApprovalAsync`, `GateAsync`, `GateReasons`), `ReviewRoundsPolicy.Route`, fix-verify, `ReviewWorkflowExecutor`, or `ReviewDtos.TitleFor`. Do not edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, `ReviewIdentity*`, `CliProfile*`, `ReviewViewer.cs`, or `CurrentUserMiddleware.cs`.

## Root cause

A moved head on a live refresh always dismisses every open gate and starts the next round.

`ReviewService.RefreshAsync` (`server/Application/Review/ReviewService.cs:813-816`), when `moved` is true and this is not the `updateOnly` path:

```csharp
run.Round += 1;
await SupersedeGatesAsync(run, $"a push moved the head to {ReviewIntake.Short(pr.HeadSha)}", now, ct);
```

`SupersedeGatesAsync` (`:877-894`) loads every gate with `Status != Done`, sets `Status = Done` and `DecidedAt` (`:883-884`), appends `superseded: {why}`, and skips the parked node (`:887-891`). It does not set `Decision` or `DecidedBy`. That matches the live run: `decidedBy` null, `decision` null, summary `superseded: a push moved the head to <sha>`.

The poller reaches this path whenever the trigger result is `NewRound` (`ReviewPoller.TriggerEvents.cs:298-347`, `updateOnly: !startRound`). A synchronize with `Updates: Auto` is `NewRound` (`ReviewTriggerResolver.cs:239-241`). Manual `POST /api/review-runs/{id}/refresh` is the same `RefreshAsync` with `updateOnly` false (`ReviewRunEndpoints.cs:531-534`).

The next round counts as bot-only again. `ReviewDecideSteps.RouteAsync` (`:80-86`) increments `BotOnlyRounds` for trigger `push`, and `ReviewRoundsPolicy.Route` (`:289-292`) returns `bot-round-limit` while findings still block and the counter is at the limit. `GateReasons` (`ReviewDecideSteps.cs:564-565`) opens another `human-review` gate. `NeedsHumanApprovalAsync` (`:122-251`) does not read the counter or a superseded gate, so a later clean round can reach `bot-approve` with nobody having decided the limit gate.

`Decision` and `DecidedBy` being null is the current supersede behaviour, not the missing check. A test that only asserts those two fields stays green on this master and is a stub.

## Behaviour change

While an open gate is the bot-round-limit `human-review`, a moved head records the new SHA and starts no round.

`IsBotRoundLimitHold(run, gate)` is true only when all of these hold:

- `gate.Status != Done`
- `gate.Kind == ReviewGateKind.ReviewGate`
- `gate.NodeId` is `human-review` (ordinal)
- some succeeded node on `run.Nodes` has `Iteration == gate.Iteration` and `Outcome == ReviewRoundsPolicy.RouteBotRoundLimit`

`ReviewRunGraph.Walk` includes nodes and does not include gates (`ReviewStore.cs:46`). Query `db.ReviewGates` the way `SupersedeGatesAsync` already does. Do not match the reason string.

On that hold, both the full refresh and the `updateOnly` refresh:

- Leave the gate `Unassigned` (or whatever open status it had). `Decision` and `DecidedBy` stay null. The parked `human-review` node stays `Waiting`. Do not append a `superseded:` reason.
- Do not increment `Round`. Do not add an iteration. Do not change `BotOnlyRounds`. Do not wake the executor. Do not call `SwitchToPendingRevisionAsync`.
- Set `BehindHeadSha` to the new head and `BehindSince` if it was null. A later push replaces `BehindHeadSha` with the newer head. `Subject.HeadSha` stays the reviewed head.
- Append `head now {ReviewIntake.Short(pr.HeadSha)}` to `gate.Reasons` when that short SHA is not already there.
- Set `antiphon/approval` pending on the new head with a new constant next to `BehindDescription` (`ReviewService.cs:1990`): `BotRoundLimitHoldDescription`, text `Human review is still required; a push does not close this gate`. Post one conversation comment the first time the run falls behind, and not the `BehindDescription` text (that text tells the author to comment `/antiphon recheck`). A second push updates the status on the newest head and does not post again.

`RequestRoundAsync` (`:933-938`) today refuses a gate only when `BehindHeadSha` is null. After the hold, `BehindHeadSha` is set, so the current condition would let `POST /api/review-runs/{id}/rounds` call `SupersedeGatesAsync` (`:983`) and set `BotOnlyRounds = 0` (`:1000`). Change the refusal: if an open bot-round-limit hold exists, throw the existing `review_run_at_gate` conflict even when `BehindHeadSha` is set. Other gates keep the current `BehindHeadSha` bypass.

`DecideAsync` (`:2642`):

- `Approve` on a hold gate whose `BehindHeadSha` is set throws `ConflictException` with code `review_gate_head_moved`. The reviewed head is not the PR head, so this decision cannot approve it. The person uses AnotherRound or Close.
- `Approve` when `BehindHeadSha` is null stays the current follow-edge path (`:2686-2690`).
- `AnotherRound` and `Close` stay the current transitions. Both clear `BehindHeadSha` and `BehindSince`. `AnotherRound` already sets `BotOnlyRounds = 0` (`:2699`) and queues intake, which reads the current PR head.

A merged or closed PR still calls `SupersedeGatesAsync` before the hold branch (`:700-707`) and still closes this gate.

## Decisions

- **D-1. Hold the gate. Do not start a round.** This is the card's first behaviour. The gate exists to stop the bot-only loop until a person decides (`design.md:108`, rounds paragraph `:979-987`). A push must not dismiss it.
  Rejected: carrying a sticky "limit was reached" flag and still reviewing (the card's second behaviour). That still spends rounds after the limit. The live run spent five rounds after 3/3.
  Rejected: a `Rounds:BotRoundLimitGateOnPush` setting of `hold | supersede`. The other value is the bug. No new setting.
- **D-2. Identify the gate by the route outcome on its iteration, not by the reason text.** The reason string is display copy (`ReviewDecideSteps.cs:565`). The outcome `bot-round-limit` is the route contract (`ReviewRoundsPolicy.cs:53`, `:289-292`).
  Rejected: holding every open gate, or every `human-review` node. An overflow `human-review` (`ReviewWorkflowExecutor.cs:567-597`) and a `DisputedFindings` gate on that node stay on today's supersede path. `TitleFor` calls every `human-review` "Human review (bot-round limit)" (`ReviewDtos.cs:136`); that title is not the predicate.
- **D-3. Approve is refused once the head has moved.** `ApplyGateApprovalAsync` stamps `walk.HeadSha` (`ReviewDecideSteps.cs:555`), which would still be the old SHA. AnotherRound is how the new head is reviewed.
  Rejected: re-running fix-verify on the push. That spends a model call and edits fix-check code this slice does not own. The card's "maybe" is not this change.
  Rejected: editing `NeedsHumanApprovalAsync` to treat a superseded limit gate as sticky. The hold means `RouteAsync` does not run again until a person decides, so a clean round cannot reach `bot-approve`.
- **D-4. Record the new head on columns that already exist.** `BehindHeadSha` / `BehindSince`, plus one `head now` reason. No migration.
  Rejected: a new `ReviewGate` column for the head.
- **D-5. Do not reuse `AnnounceBehindAsync`'s recheck comment.** `BehindDescription` (`:1990`) says to comment `/antiphon recheck`. D-1 makes that comment a lie for this gate, because `RequestRoundAsync` stays `review_run_at_gate`. The hold has its own status text and one comment.
- **D-6. The red witness asserts gate status, not `Decision`.** On this master `SupersedeGatesAsync` leaves `Decision` and `DecidedBy` null. `gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned)` fails: the value is `Done` (`:883`).

## Ground truth

| What the card says | What `origin/master` `9c870a16` does |
|---|---|
| After 3 bot-only rounds a human gate opens, and author pushes do not reset the counter (`design.md:108`, `:979-987`). | The counter is not reset by the push. The gate is closed with no decision (`ReviewService.cs:813-816`, `:877-894`), `Round` increments, and the next `push` iteration counts as bot-only again (`ReviewDecideSteps.cs:80-86`, `ReviewRoundsPolicy.cs:289-292`). |
| A person must Approve, ask for another round, or Close. | No decision is stored. The next push opens another gate. `RequestRoundAsync` is the escape once `BehindHeadSha` is set (`:933-938`, `:983`, `:1000`). |
| A clean round must not bot-approve past an undecided limit gate. | `NeedsHumanApprovalAsync` (`:122-251`) does not read the counter. `bot-approve` follows `needs-human-approval[no]` (`design.md:330`). |
| X-8 says a moved head closes the parked gate (`test-backlog-api.md:175`). | That is what `SupersedeGatesAsync` does for every open gate, and it is untested. This plan keeps it for every gate except the hold. |

Existing tests affected: none assert this hold. `ReviewSignInApiTests.Refresh_retires_the_old_reviewer_and_accepts_only_the_current_pack_credential` pushes during a reviewer node, not this gate. Impacted-classes (CARD-1782): none. `tests/impacted-classes.json` matches `server/Application/Review/Checks/Seed/**` only (`review-check-seeds`), not `ReviewService.cs`. No migration, public DTO, route, operation label, or remote-script change.

## Slices

### S1 — red witness, committed before the production edit

New `tests/Antiphon.Tests/Review/ReviewBotRoundLimitGateHoldTests.cs`. `[Category("Integration")]`. `[ClassDataSource<Factory>(Shared = SharedType.PerClass)]`. Nested `Factory : AntiphonWebAppFactory` copies the override in `ReviewWorkflowScopedSaveApiTests.Factory` (`:219-237`): replace `ICodeHost` with one `ScriptedCodeHost` (`RefuseReusedNumbers = true`), `ReviewExecutorSettings.Enabled = false`, polling disabled, `AllowViewerHeader = true`, `DefaultViewerLogin = "ops"`. No decision chain and no model call. The executor stays off, so AnotherRound only queues intake.

Each test opens its own PR number on that host (`ScriptedCodeHost.Open`, `ScriptedPr.Push` / `Close` in `ReviewEndToEndFakes.cs`). Seed a run the way `ReviewWorkflowApiTests.SeedAsync` (`:904-936`) pins the default workflow, then add the rows below directly. Do not walk the pipeline.

Shared hold seed: subject GitHub, `AuthorLogin = "author"`, `PrNumber` unique, `HeadSha` 40 `b`s, `BaseRef = "main"`. Run `AtGate`, `HumanGate`, `WaitingOn = Humans`, `Round = 3`, `BotOnlyRounds = 3`, `BehindHeadSha` null. Iteration 1, `Round = 3`, `HeadSha` the same 40 `b`s. Nodes, all `ItemKey` null: intake sequence 1 succeeded; route sequence 2 succeeded with `Outcome = "bot-round-limit"`; `human-review` sequence 3 `Waiting`. Gate `Kind = ReviewGate`, `NodeId = "human-review"`, iteration 1, `Unassigned`. Viewer `ops` is not the author, so `CannotDecideReason` (`ReviewService.cs:2850`) does not refuse.

`POST /api/review-runs/{id}/refresh` returns 202 after `RefreshAsync` finishes (`ReviewRunEndpoints.cs:531-534`).

| Method | On this master |
|---|---|
| `Push_while_the_bot_round_limit_gate_is_open_leaves_it_open` | **Red.** First assertion, before any later check: `gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned)`. Received `Done` (`SupersedeGatesAsync` line 883, called from `RefreshAsync` lines 814-816). Then, once that holds: `Decision` and `DecidedBy` null, no reason starting `superseded:`, parked node `Waiting`, `Round` 3, `BotOnlyRounds` 3, one iteration, `Status` `AtGate`, `BehindHeadSha` the new head, reasons contain `head now` plus `ReviewIntake.Short` of that head (seven `c`s when the new head is 40 `c`s). The new head's `antiphon/approval` description equals the literal `Human review is still required; a push does not close this gate`. S1 must not reference `BotRoundLimitHoldDescription`; that constant does not exist until S2. No comment body contains `ReviewService.BehindDescription`. A second push to 40 `d`s keeps one iteration, moves `BehindHeadSha`, and adds no second comment. The same method then drives one other run through internal `RefreshAsync(..., updateOnly: true)`. |
| `Request_round_after_a_push_on_the_bot_round_limit_gate_stays_review_run_at_gate` | **Red.** Push, then `POST /api/review-runs/{id}/rounds`. Problem `code` is `review_run_at_gate` (`ReviewWorkflowApiTests.AssertProblemAsync`, `:616-621`). On this master the push already queued a round, so the code is `review_run_busy` (`ReviewService.cs:961-963`). Gate still open after the 409. |
| `Approve_after_a_push_on_the_bot_round_limit_gate_is_review_gate_head_moved` | **Red.** Push, then `POST /api/review-gates/{gateId}/decision` with `decision = "Approve"`. Problem `code` is `review_gate_head_moved`. On this master the gate is already `Done`, so the code is `review_gate_decided` (`:2738-2740`). |
| `Another_round_after_a_push_starts_intake_and_resets_bot_only_rounds` | **Red** on this master (`review_gate_decided`). After the fix: 200, gate `Decision` `AnotherRound`, `BotOnlyRounds` 0, `BehindHeadSha` and `BehindSince` null, a new iteration `Trigger` `another-round`, run `Queued`. The same method posts `Close` on a second seeded run: after the fix, 200, `Decision` `Close`, run `Closed`, both behind columns null, no new iteration. Do not wait for a walk. |
| `Push_while_an_approval_gate_is_open_still_supersedes_it` | **Green** on this master. Same seed with `NodeId` `human-approve`, `Kind` `ApprovalGate`, route outcome `clean`. After the push the gate is `Done`, a reason starts `superseded: a push moved the head`, `Round` is 4, new iteration trigger `push`. The same method also seeds an overflow `human-review` gate (`Kind` `ReviewGate`, route outcome `findings`, not `bot-round-limit`) and expects that same supersede. |
| `A_closed_pull_request_still_supersedes_the_bot_round_limit_gate` | **Green** on this master. `ScriptedPr.Close()`, then refresh. Gate `Done`, a reason starts `superseded: the PR was closed`, run `Closed`. The same method merges a second PR (`ScriptedPr.Merge()`) and expects `superseded: the PR was merged` and run `Merged`. |
| `Approve_with_no_new_head_still_accepts` | **Green** on this master. No push. `POST .../decision` `Approve` is 200. `BotOnlyRounds` is 0. Run is `Queued` because the iteration has a head (`DecideAsync` `:2686-2690`). |

Commit S1 before editing `ReviewService`. The class is seven `[Test]` methods, `[Category("Integration")]`, not `Slow` and not `Unit`. The four extensions above stay inside those methods, so CP-1 is still 7 executed, 4 failed, 3 passed. Run the class once at that commit (CP-1). Do not loosen an assertion to make CP-1 exit 0. S1 compiles against this tree: it asserts the hold description as a literal and `ReviewService.BehindDescription`, and it does not name `BotRoundLimitHoldDescription`.

### S2 — the hold

Edits named in the overlap table. `HoldBotRoundLimitHeadAsync` is the status, the one comment, and the reason append, called from `RefreshAsync` for both the `moved && !updateOnly` path (instead of `:813-816`) and the `updateOnly` path (instead of `AnnounceBehindAsync` when the hold matches). The closed/merged return stays above that branch. In this same commit, bind the S1 literal: `ReviewService.BotRoundLimitHoldDescription` equals `Human review is still required; a push does not close this gate`, and the push test may assert that equality. That is not a new test.

The design sentence at `design.md:979` gains one clause: an author push does not close an open bot-round-limit `human-review` gate and does not start a round. The X-8 cell (`test-backlog-api.md:175`) gains one clause: that supersede does not apply to the bot-round-limit `human-review` gate, which stays open (CARD-2410). No other doc edit.

## Verification design

Confirmed on this tree, not on the card's older line numbers. `RefreshAsync` lines 814-816 still call `SupersedeGatesAsync` when `moved` is true on the full refresh. `SupersedeGatesAsync` line 883 sets `Status = Done`. `gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned)` in `Push_while_the_bot_round_limit_gate_is_open_leaves_it_open` is red there, before any later assertion. `Decision` and `DecidedBy` staying null is not the witness.

The seven methods stay seven. Overflow `human-review`, the merged PR, and `Close` are further cases inside the approval, closed, and AnotherRound methods. `updateOnly: true` is a further case inside the push method. CP-1 stays 7 executed, 4 failed, 3 passed.

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `ReviewService.RefreshAsync` (664-861): terminal return 700-707, `updateOnly` 729-751, push supersede 813-816 | V-1 is the full refresh (`POST /refresh`, `updateOnly` false, `ReviewRunEndpoints.cs` 531-534). The same method's second run calls internal `RefreshAsync` with `updateOnly: true`. R-3 and R-4 are the terminal return, which stays above the hold. |
| `SupersedeGatesAsync` 877-894, assignment at 883 | V-1's first assertion. R-1 and R-2 still expect `Done` and a `superseded:` reason. |
| `RequestRoundAsync` 933-938, 983, 1000 | V-2. On this master the push has already queued the run, so the code is `review_run_busy` (961-963), not `review_run_at_gate`. |
| `DecideAsync` 2642-2728 and `OpenGateAsync` 2808-2814 | V-3, V-4, V-5, R-5. On this master the gate is already `Done`, so Approve, AnotherRound, and Close are `review_gate_decided`. |
| `AnnounceBehindAsync` 1992-2020, `BehindDescription` line 1990, `ReviewPoller.TriggerEvents.cs` 344-347 (`updateOnly: !startRound`) | V-1's comment and status oracles. The poller is not driven. The direct `updateOnly` call is the second entry. |
| `ReviewWorkflowExecutor.FollowAsync` 567-597, `pr-review.yaml` `human-review` and `human-approve`, `ReviewRoundsPolicy.RouteBotRoundLimit`, `ReviewDtos` title at line 136 | R-2's seed is a `human-review` gate whose route outcome is `findings`. The title string is not the predicate. Overflow retargets the walk; it does not write `bot-round-limit`. |
| `ReviewWorkflowScopedSaveApiTests.Factory` 219-237, `ReviewWorkflowApiTests.SeedAsync` 904-936, `AssertProblemAsync` 616-621, `ScriptedCodeHost.Open`, `ScriptedPr.Push`, `Close`, `Merge`, `ConversationReplies`, `Status` | Recipe below. `RefuseReusedNumbers` keys PRs by number, so every `Open` in the class uses a new number. |

`RefreshAsync` returns without touching the gate when every iteration has a null `HeadSha` (line 671) or the current iteration still has a pending intake node (line 677). The seed sets the iteration `HeadSha` and marks intake `Succeeded`. That is the reachability condition for every refresh case.

### Delivery inventory

The hold adds no queue, session, or UserPrompt delivery. Two synchronous code-host writes replace `AnnounceBehindAsync` on this gate: `antiphon/approval` (`ReviewWalk.ApprovalStatusContext`) pending on the new head, and one conversation comment the first time the run falls behind. The producer is the hold helper called from both refresh entries. The destination is the scripted host. Persistence of the head is `BehindHeadSha` and `BehindSince` on the run, plus the `head now` reason on the gate. The comment and status are not rows in our database.

The recipient oracle is `ScriptedPr.Status("antiphon/approval", newHead)` and that PR's `ConversationReplies`, read after the refresh returns, scoped to that PR number. A second push replaces `BehindHeadSha`, updates the status on the newest head, and adds no reply. `POST /refresh` returning 202, and a run saved as `AtGate`, are not the delivery receipt.

Substitute: `ScriptedCodeHost`, in process. There is no busy, already-eligible, or enqueue-failure queue case, because there is no queue. A `CodeHostException` on the status or the comment stays best-effort, as `AnnounceBehindAsync` already swallows it; forcing that exception is out of scope. The executor stays disabled, so "the executor was not woken" is observed as run `AtGate`, one iteration, and no new node, not as a transcript.

The description literal is unbound until S2 adds `ReviewService.BotRoundLimitHoldDescription` with that exact text. S1 asserts the literal. S2 may add one equality from the constant to the literal in the same commit as the constant. That line is the binding. It is not an eighth test.

### Proves it works now

| ID | Recipe, variant, reachability | Oracle and classification |
|---|---|---|
| V-1 | `Push_while_the_bot_round_limit_gate_is_open_leaves_it_open`. Hold seed, `ScriptedPr.Push` to 40 `c`s, `POST /refresh`. Then a second push to 40 `d`s. Then a second run, internal `RefreshAsync` with `fresh` set and `updateOnly: true`. Iteration `HeadSha` is set, so refresh reaches the push branch. | First assertion: gate `Unassigned`. Then no `superseded:` reason, parked node `Waiting`, `Round` 3, `BotOnlyRounds` 3, one iteration, run `AtGate`, `BehindHeadSha` and one `head now` reason, status description equals the hold literal, no reply contains `BehindDescription`, and the second push does not add a reply. The `updateOnly` run stays `Unassigned` and also has no `BehindDescription` reply. **Integration. Baseline red** at the first assertion (`Done`). The `updateOnly` comment check is also red on this master and is not reached while the first assertion fails. |
| V-2 | `Request_round_after_a_push_on_the_bot_round_limit_gate_stays_review_run_at_gate`. Push, then `POST /rounds`. Assert the problem code before re-reading the gate. | 409 `review_run_at_gate` via `AssertProblemAsync`. Gate still open. **Integration. Baseline red:** `review_run_busy`. |
| V-3 | `Approve_after_a_push_on_the_bot_round_limit_gate_is_review_gate_head_moved`. Push, then `POST /api/review-gates/{id}/decision` with `decision` `Approve`. | 409 `review_gate_head_moved`. **Integration. Baseline red:** `review_gate_decided` from `OpenGateAsync`. |
| V-4 | `Another_round_after_a_push_starts_intake_and_resets_bot_only_rounds`, first run. Push, then `AnotherRound`. Do not wait for a walk. | 200, `Decision` `AnotherRound`, `BotOnlyRounds` 0, both behind columns null, one new iteration trigger `another-round`, run `Queued`. **Integration. Baseline red:** `review_gate_decided`. |
| V-5 | Same method, second run and its own PR number. Push, then `Close`. | 200, `Decision` `Close`, run `Closed`, both behind columns null, no new iteration. **Integration. Baseline red:** `review_gate_decided`. The method is one of the four CP-1 failures. |

### Guards the regression

| ID | Variant inside the named method | Decisive assertion and classification |
|---|---|---|
| R-1 | `Push_while_an_approval_gate_is_open_still_supersedes_it`. `Kind` `ApprovalGate`, node `human-approve`, route outcome `clean`. | Gate `Done`, a reason starts `superseded: a push moved the head`, `Round` 4, new iteration trigger `push`. **Integration. Baseline green.** |
| R-2 | Same method, second run. `Kind` `ReviewGate`, node `human-review`, route outcome `findings` (no `bot-round-limit` node on that iteration). | Same supersede oracle as R-1. **Integration. Baseline green.** This is the negative for a predicate that holds every `human-review` node. |
| R-3 | `A_closed_pull_request_still_supersedes_the_bot_round_limit_gate`. `ScriptedPr.Close()`, then refresh. | Gate `Done`, reason starts `superseded: the PR was closed`, run `Closed`. **Integration. Baseline green.** |
| R-4 | Same method, second run. `ScriptedPr.Merge()`, then refresh. | Gate `Done`, reason starts `superseded: the PR was merged`, run `Merged`. **Integration. Baseline green.** |
| R-5 | `Approve_with_no_new_head_still_accepts`. No push. | 200, `BotOnlyRounds` 0, run `Queued`. **Integration. Baseline green.** |

### Guard inventory

| ID | Guard | Control |
|---|---|---|
| G-1 | D-1. An open bot-round-limit `human-review` gate stays `Unassigned` on a full refresh. No new round. | PC-1 |
| G-2 | D-3. `Approve` while `BehindHeadSha` is set throws `review_gate_head_moved`. | PC-2 |
| G-3 | D-1. `POST /rounds` stays `review_run_at_gate` after the hold has set `BehindHeadSha`. | PC-3 |
| G-4 | D-2. An approval gate still supersedes on a push. | PC-4 |
| G-5 | D-2. An overflow `human-review` gate whose route outcome is not `bot-round-limit` still supersedes. | PC-5 |
| G-6 | D-1. A closed PR still supersedes this gate before the hold. | PC-6 |
| G-7 | D-1. A merged PR still supersedes this gate before the hold. | PC-7 |
| G-8 | D-3. `AnotherRound` is still accepted once the head has moved. | PC-8 |
| G-9 | D-3. `Close` is still accepted once the head has moved. | PC-9 |
| G-10 | D-3. `Approve` with `BehindHeadSha` null still follows the edge. | PC-10 |
| G-11 | D-5. The hold's status and comment are not `BehindDescription`. | PC-11 |
| G-12 | D-5. The `updateOnly` entry uses that hold announcement, not `AnnounceBehindAsync`. | PC-12 |

Twelve guards, twelve controls, no missing control, no control mapped twice. A second comment on the second push is an assertion inside V-1, not its own control: a duplicate comment does not close the gate or approve a stale head.

### Positive controls

SourceLanding Mutation, after Review. Not part of the checkpoint table. Every control edits `ReviewService.cs`, so the cycles run one at a time and the source is restored between them. Each red and each green is one method through the build slot, native output, no `-o`. A build or fixture error is not a red. Zero tests are not a red. Code runs V/R. Review judges the pre-land tests. Mutation runs the controls.

```text
scripts/antiphon build-slot --label c2410-pc -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewBotRoundLimitGateHoldTests/Push_while_the_bot_round_limit_gate_is_open_leaves_it_open'
```

Replace the method name for the other controls. PC-5 uses the approval method. PC-7 uses the closed method. PC-9 uses the AnotherRound method. Order each method's assertions so the named oracle is the one that fails.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | `IsBotRoundLimitHold` returns false. | Push method. `gate.Status` is `Done`, expected `Unassigned`. |
| PC-2 | Delete the `review_gate_head_moved` throw in `DecideAsync`. | Approve-after-push method. 200 instead of 409 `review_gate_head_moved`. |
| PC-3 | Keep only the old `BehindHeadSha is null` refusal in `RequestRoundAsync`. | Rounds method. Not 409 `review_run_at_gate` (the request returns 200 and the gate is `Done`). |
| PC-4 | `IsBotRoundLimitHold` returns true for every open gate. | Approval method, approval-gate assertion. Status stays `Unassigned`, expected `Done`. |
| PC-5 | Drop the `bot-round-limit` outcome check, so every open `human-review` is a hold. | Approval method, overflow assertion. The approval gate still supersedes. The overflow gate stays `Unassigned`. |
| PC-6 | Match only `Merged` in the terminal-state condition. | Closed method, closed assertion. The closed gate stays `Unassigned`. The merged assertion still passes. |
| PC-7 | Match only `Closed` in the terminal-state condition. | Closed method, merged assertion. The merged gate stays `Unassigned`. The closed assertion still passes. |
| PC-8 | Throw `review_gate_head_moved` for `AnotherRound` when `BehindHeadSha` is set. | AnotherRound method, AnotherRound assertion. 409 `review_gate_head_moved`. The Close case still returns 200. |
| PC-9 | Throw `review_gate_head_moved` for `Close` when `BehindHeadSha` is set. | AnotherRound method, Close assertion. 409 `review_gate_head_moved`. AnotherRound still returns 200. |
| PC-10 | Throw `review_gate_head_moved` even when `BehindHeadSha` is null. | `Approve_with_no_new_head_still_accepts`. 409 instead of 200. |
| PC-11 | Post `BehindDescription` from the hold helper. | Push method, HTTP comment or status assertion, after the status assertion has passed. A reply contains `BehindDescription` or the status text is not the hold literal. The gate stays `Unassigned`. |
| PC-12 | Leave the `updateOnly` branch on `AnnounceBehindAsync`. | Push method, `updateOnly` comment assertion. That reply contains `BehindDescription`. The HTTP refresh still uses the hold text. |

### Out of scope

- The card's sticky-limit behaviour and a `hold | supersede` setting. D-1 rejected both.
- Re-running fix-verify on the push, and any edit to `NeedsHumanApprovalAsync`, `ReviewDecideSteps`, `ReviewRoundsPolicy.Route`, the executor, or `TitleFor`.
- A `DisputedFindings` gate. `IsBotRoundLimitHold` requires `Kind == ReviewGate`. R-2 is the `human-review` negative that shares the node id and the kind.
- Driving the poller, Kafka, or a debounce. The two `RefreshAsync` entries are `POST /refresh` and one direct `updateOnly: true` call.
- A forced `CodeHostException` on the status or the comment.
- Session input, a review queue, or a UserPrompt transcript. This change does not deliver either.
- An eighth `[Test]`, a `Slow` category, or a second `### Checkpoints` heading.

### Existing tests affected

None. No existing class asserts this hold. `ReviewSignInApiTests.Refresh_retires_the_old_reviewer_and_accepts_only_the_current_pack_credential` pushes during a reviewer node, not this gate. Impacted-classes (CARD-1782): none. `tests/impacted-classes.json` matches `server/Application/Review/Checks/Seed/**` only, not `ReviewService.cs`. No migration, public DTO, route, operation label, or remote-script change. The new class is `tests/Antiphon.Tests/Review/ReviewBotRoundLimitGateHoldTests.cs`.

### Checkpoints

Closed list. One heading. One isolated build per row, and the two rows cannot share a build: their `After` groups differ, and the importer refuses a reuse across `After`. Each build is a fresh `bin-<name>/` directory with a trailing forward slash. CP-1 runs only at the S1 commit, `--rows CP-1`. Exit 1 with 7 executed, 4 failed, 3 passed is that row's witness. The push method's first failed assertion is `Unassigned` but was `Done`. Do not re-run CP-1 at the S2 SHA, and do not put CP-1 in the Review validate set. CP-2 runs only at the S2 commit, `--rows CP-2`, and is the green receipt. A CP-2 failure is fixed and CP-2 is re-run. No `--runner` and no `--platform`. Lane Any.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2410-red/` | c2410-hold-red | `/*/*/ReviewBotRoundLimitGateHoldTests/*` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4, R-5 | ReviewBotRoundLimitGateHoldTests; 7 executed, 4 failed, 3 passed; push method fails Unassigned but was Done | 9 | 8 | true |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2410/` | c2410-hold | `/*/*/ReviewBotRoundLimitGateHoldTests/*` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4, R-5 | ReviewBotRoundLimitGateHoldTests; 9 executed, 9 passed, 0 failed | 9 | 8 | true |

`Min` is 9 because nine `[Test]` methods execute: the original seven, the approve race, and the overlapping update-only reasons. None are `[Arguments]`. Extra cases inside a method are one execution. The filter is one class, so the roster token is `ReviewBotRoundLimitGateHoldTests`. No other class has that name. The class carries `[Category("Integration")]` only.

CP-1, from the S1 commit. Exit 1 is the witness.

```text
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2410-bot-round-limit-gate-hold-plan.md --expected-source-sha <S1 HEAD> --rows CP-1
```

CP-2, from the S2 commit:

```text
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2410-bot-round-limit-gate-hold-plan.md --expected-source-sha <S2 HEAD> --rows CP-2
```

### Cost

- Ordinary V/R floor (Code) is 8 + 8 = 16 minutes, the sum of `EstimatedMinutes`. Both figures are provisional. This dispatch did not measure a p95, so the column is not 2x p95 and is not raised. No row is expected over 30 minutes. No Debug task for the ordinary floor.
- The derived total deadline `max(30, 2*16+10)` is 42 minutes and is left as the tool default. Do not set `totalTimeoutMinutes` below that.
- Mutation floor is 12 cycles x 8 minutes = 96 minutes, provisional. One cycle is a method-scoped red, a restore, and the same method green. Each half is an incremental `Antiphon.Tests` build plus one host boot. Run one cycle at a time. Do not batch the twelve into one selection: a single sitting of all twelve is past 30 minutes, and R1 would then want a Debug task. Each cycle stays under that line.
- Code verification total is the 16 minute ordinary floor. The post-land total, ordinary plus mutation, is 16 + 96 = 112 minutes, estimated.
- Method scope does not save a build. Each mutant edits `ReviewService.cs`, so the next cycle rebuilds anyway. The saving against running the other six methods is the body time of those methods, under a minute a cycle. The requirement is the single-assertion blame, not a shorter build.
- R10. Each test body starts no child process. `ScriptedCodeHost` and the HTTP client are in process. The class factory boots one web host and clones one schema (`SharedType.PerClass`); `TestDbFixture`'s container is the assembly's. No per-test git, dotnet, or CLI start. No seam is missing, and no budget gap sends this back to Plan. Assertions stay on the run and the PR the test opened. No new `[Timeout]`. The project default stands. The row deadline stays `max(15, 3 * 8)` = 24 minutes. Slot wait is separate from the 16 (CARD-1531). Recording is the row `report.json` and the CHECKPOINT line. Snapshot, seed, and external-call spans stay unknown until that report records them. Unattributed time stays remainder.

## Performance budget

The selection is CP-1 and CP-2. No full `Antiphon.Tests` assembly, no AppHost, no extra container. The assembly's `TestDbFixture` container is the one already shared by the suite. This factory clones one schema on first use (`AntiphonWebAppFactory`, about 100–300 ms plus the startup version check) and the class shares that host (`SharedType.PerClass`). R3 is that one host, not a host per test. Four methods open a second scripted PR in the same test. That is another in-process HTTP call, not another host and not a child process. The verification Cost section is the refined budget, including the mutation floor and the R10 count.

This dispatch did not measure a p95. Eight minutes is provisional: one `Antiphon.Tests` build plus a class whose bodies are seed, one or two HTTP calls, and a DB read, with the executor off so there is no model call. It is not a measured p95. If the first CP-1 wall exceeds 8 minutes, report the measured minutes in the Code report. Do not raise the column to hide a hang.

Phases, steady state: build-slot wait (printed on the CHECKPOINT line, not part of the 16), build, host boot, HTTP body, dispose. There is no per-test migration. Snapshot, seed, and external-call spans are unknown until the row's `report.json` records them. Unattributed time stays remainder, not zero.

No new `[Timeout]`. The project default stands. The checkpoint row deadline is `max(15, 3 * 8)` = 24 minutes. That is the tool formula (`PlanTableImporter` sets `TimeoutMinutes` from `3 * EstimatedMinutes`, floor 15), not a measured 2x p95. A 2x budget cannot be derived until CP-2 records a duration. Do not add a longer test timeout ahead of that.

Recording is the row `report.json` and the CHECKPOINT line. Slot wait is separate from the 16 minute floor (CARD-1531).

## Mutation pack

The twelve controls, their defects, and their method filters are the positive-control table in the verification section. That table is the pack. They run after Review, one at a time, because every one edits `ReviewService.cs`.

## Restart and migration

No migration and no new setting. No restart is part of this plan. The hold runs in the server process that next starts with the landed commit. A master land does not itself restart a host. Do not name a machine or a fleet location.
