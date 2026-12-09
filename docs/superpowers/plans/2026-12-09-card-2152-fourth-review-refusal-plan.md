# CARD-2152 Refuse a fourth Review at dispatch

Base `d15cb34c1d0ab0424664fd24490bc29861cfd34b` (this branch tip). `origin/master` at plan time is `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b`. No `CARD-2152` commit on it, and no commit since the base touches `ReviewRoundGuard` or `review_round_limit`. Triage `0fc8c9c4` is confirmed on that base: `ReviewRoundGuard` records a `review_round_limit` warning and the Review is still created (`server/Application/Services/ReviewRoundGuard.cs` lines 8-12, `server/Application/Services/AgentTaskService.cs` lines 1476-1491). Card history is empty. The card is Backlog, High/Soon.

Complexity S. One predicate already in the guard, one branch at the existing create call, the operator decision line read from the goal, and the owner text. No schema, no route, no DTO, no CLI flag.

Runner-defaults revision 2 was read, and the session-runner list was read. CP-1 and CP-2 are Integration. CP-3 is Unit. Omit `--runner` and `--platform`.

## Decisions

D-1. Same subject and the round count stay the guard's existing inputs. `ReviewRoundGuard.DeclaredRound` is the first `round N` or `round: N` (ASCII digits, same line, the regex at lines 25-26). `ReviewRoundReader.CompletedReviewIdsAsync` is the card's Succeeded Review task ids, oldest first (`server/Infrastructure/Data/ReviewRoundReader.cs` lines 10-15). `Evaluate` (lines 38-49) already decides: a declared round above `MaxRounds` (3) is over the limit even when the card has fewer than three Succeeded Reviews; a goal that declares nothing is over the limit when that list has at least three ids; a declared round of 1, 2, or 3 is inside the limit whatever the count. `EvaluateAsync` (lines 51-58) still returns null when `cardId` is null, so an unbound Review is not counted. This plan does not change `DeclaredRound`, the query, or that null-card skip.

Rejected: a new subject key. The server still cannot tell which slice a Review covers. A new subject on a card that already has three Succeeded Reviews is admitted by declaring `round: 1 of 3`, `round: 2 of 3`, or `round: 3 of 3`, which is the declared form the guard already prefers.

Rejected: counting plan reviews separately. A plan review is a Review task. The owner text already says so (line 939). The declared form is how a later code Review names its own round.

D-2. An over-limit Review is a dispatch refusal, not a warning. `CreateCoreAsync` already calls `EvaluateAsync` only when `request.Role == AgentTaskRole.Review` (lines 1478-1491), before the insert transaction at line 1780. When the guard returns a message and the goal has no decision line, throw `ConflictException` with that message and code `review_round_limit`. `ExceptionMiddleware` already writes HTTP 409 and problem-details `code` from `HttpException` (`server/Api/Middleware/ExceptionMiddleware.cs` lines 64-77). No task row and no timeline event are written. `Evaluate` itself still returns the message and does not throw, so `ReviewRoundsPolicyTests` keeps calling it.

The message keeps today's facts (the code, `declares round N` or `already has N completed Review tasks` plus the short ids, and `next: decide`) and replaces the stop sentence at lines 40-41 with: do not dispatch another Review; re-slice with a fail-closed or subtractive repair and land that slice, or ask the operator (`docs/orchestration-loop.md#review-rounds`). Rounds 2 and 3 are unchanged: rules 2 and 3 stay diff-only and, for round 3, blocker-only. This plan does not check the diff.

Rejected: HTTP 422. The request is well formed. The conflict is the round count, the same family as `concurrency_limit`.

Rejected: making `Evaluate` throw. The pure function is the message, and the query-fault path needs that message without a refusal.

D-3. The operator decision token is one whole goal line, read by a new `ReviewRoundGuard.HasDecisionToken`:

```
operator-decision: review-round-limit
```

`DecisionToken` is the constant `review-round-limit`. The regex is case-sensitive, multiline, and the whole line: optional leading and trailing horizontal whitespace, the literal `operator-decision:`, optional horizontal whitespace, then the token and nothing else. `operator-decision:review-round-limit` matches. A different case, the underscore code `review_round_limit`, a trailing word, or the same words mid-sentence does not. When the guard returns a message and the line matches, `CreateCoreAsync` does not throw. It appends `Admitted with operator decision token review-round-limit.` to that message and stores the warning the way today's over-limit path does, including the timeline Warning. A token on a Review that is inside the limit changes nothing.

Rejected: a `CreateAgentTaskRequest` flag or CLI switch. That edits `server/**/Dtos/**`, which is the `contracts` row in `tests/impacted-classes.json` (`ContractSnapshotTests`), plus `DelegateCli` and the handoff override list. The brief already carries the goal, and the guard already reads it.

Rejected: a card-revision id. This card has no revisions, and the guard has no revision query.

D-4. A fault in the guard stays CARD-1647 D-1. The catch at `AgentTaskService.cs` lines 1485-1488 still logs without the goal, still creates the Review, and still warns `review_round_limit: the round check failed ({exception type}); the Review was created unchecked.` A fault is not evidence of a fourth round. Refusing every Review when the count query fails would stop rounds 1, 2, and 3.

D-5. The author self-review is one sentence on the owner rule, not a create check. Before the next handoff the author self-reviews against the blocker rubric (data loss, integrity, availability, secrets). The server cannot see that the author did it.

Rejected: a second goal attestation the server requires on every Review. That would refuse round 1.

D-6. CARD-1647 stays as history. The code `review_round_limit`, the count sentence, and the timeline warning on an admitted token or a query fault remain. The owner paragraph records that CARD-1647 warned and still created the task, and that CARD-2152 refuses the create. Do not delete the guard or retcon the old tests' names: `Evaluate` still returns the message those tests assert.

## Ground truth

| Assumption | What the code does |
|---|---|
| A fourth Review is refused at create | `ReviewRoundGuard` lines 8-12 say the server flags rather than refuses. `AgentTaskService.cs` lines 1476-1491 append the message to `warning` and continue. `C1647_a_fourth_review_on_a_card_is_flagged_at_creation` expects a created task. |
| The round and the subject are known | `DeclaredRound` reads the first same-line ASCII round. The reader counts Succeeded Reviews on the card only. A null card skips the check (lines 54-55). Failed, Canceled, and Working Reviews are not completed (`C1678`). |
| Rounds 2 and 3 are diff-only and round 3 is blocker-only | That is the brief at `docs/orchestration-loop.md` lines 921-937. Nothing in `Evaluate` reads the diff. |
| The operator can allow another round | No decision line and no create field exist. `IgnoreConcurrencyLimit` and the other bypass flags are unrelated. |
| A guard fault blocks create | The catch creates the Review and warns that the round was not checked (`C1647_a_round_guard_fault_still_creates_the_review`). |

## Refusal

Over the limit, no decision line: 409, problem-details `code` `review_round_limit`, `detail` equal to `Evaluate`'s message. The orchestrator does not retry the same create. It re-slices with a fail-closed or subtractive repair and lands that slice, or it asks the operator. A further Review of this subject is a new create whose goal carries the decision line.

Over the limit, decision line present: 201, and the task warning contains the guard message plus `Admitted with operator decision token review-round-limit.`

Inside the limit, including a declared round of 1, 2, or 3 on a card with many Succeeded Reviews: create as today, no `review_round_limit` warning.

No card: create as today.

Guard fault: create as today, with the unchecked warning.

## Slices

S1. Add two tests to `tests/Antiphon.Tests/Application/AgentTaskCardBindingTests.cs`. Commit them red. No production edit.

`C2152_declared_fourth_review_is_refused_and_writes_no_task`: a Review goal `round: 4 of 3`, a bound card, no prior Reviews. `Should.ThrowAsync<ConflictException>`. `Code` is `ReviewRoundGuard.Code`, `StatusCode` is 409, the message contains `declares round 4`, `fail-closed or subtractive`, and `next: decide`. The card has no Review task afterwards. Today `CreateAsync` returns a task, so the throw fails.

`C2152_operator_decision_token_admits_and_records_the_warning`: the same goal plus its own line `operator-decision: review-round-limit`. Create succeeds, the warning contains `ReviewRoundGuard.Code` and `Admitted with operator decision token review-round-limit.`, and the timeline has a Warning whose detail contains the code. Today the warning does not contain that admit sentence.

S2. Replace the stop sentence in `ReviewRoundGuard.Evaluate`. Add `DecisionToken` and `HasDecisionToken`. In the `CreateCoreAsync` block at lines 1476-1491, throw the 409 when the message is non-null and the token is absent; append the admit sentence and keep the warning when the token is present. Leave the catch as it is. Update the class comment (lines 8-12) and the service comment (lines 1476-1477).

Update these existing integration tests in the same commit so they match the refusal. Do not rename them except the non-ASCII one, whose name would become false:

- `C1647_a_fourth_review_on_a_card_is_flagged_at_creation`: the undeclared goal on three Succeeded Reviews throws the same 409 and the message still names the card and the three short ids; the fresh card still creates with no `review_round_limit` warning.
- `C1678_only_succeeded_reviews_count_toward_the_round_limit`: Failed, Canceled, and Working still create with no warning; three Succeeded Reviews throw.
- `C1647_a_non_ascii_round_digit_still_creates_the_review` renamed to `C2152_a_non_ascii_round_digit_is_undeclared_and_the_count_refuses`: a fullwidth digit does not declare a round, so three Succeeded Reviews refuse.
- `C1676_a_colon_less_fourth_round_is_flagged_at_creation_and_a_malformed_one_still_creates`: `REVIEW ROUND 4 OF 3` throws and writes no task; the malformed fullwidth goal still creates with no round warning.
- `C1647_a_round_guard_fault_still_creates_the_review`: unchanged. It stays in the green filter so the fault path cannot flip to a refusal.

Add `C2152_the_decision_line_matches_only_its_own_line` to `ReviewRoundsPolicyTests`, eight `[Arguments]` rows: the exact line; the line with surrounding horizontal whitespace; the line under `round: 4 of 3`; `operator-decision:review-round-limit`; a trailing word; `Operator-decision: review-round-limit`; `operator-decision: review_round_limit`; and the token mid-sentence. The first four match. The last four do not. That is eight rows. `HasDecisionToken` does not exist on the base, so this method is added with the helper rather than in S1.

S3. Docs only. In `docs/orchestration-loop.md` item 4 (line 924), keep `There is no round 4` and add that dispatch refuses the create with 409 `review_round_limit` unless the goal carries the decision line, and that the author self-reviews against the blocker rubric before the next handoff. Replace the sentence at line 939 that says creating a Review flags a fourth round without refusing it. Keep the parser, the several-slice warning, and the plan-review sentence. State that CARD-1647 warned and still created the task. Do not edit the round 2 sample at lines 930-937.

Add the 409 next to the other create refusals in `docs/antiphon-api.md` (the `POST /api/agent-tasks` blockquotes around lines 680-706): 409 `review_round_limit`, the re-slice or ask instruction, and the decision line that admits. In `.claude/skills/antiphon-orchestrator/SKILL.md` line 33, keep `no round 4` and add that a fourth Review create is that 409 unless the goal has the decision line.

In `C1647_review_rounds_owner_text_keeps_every_rule`, keep every phrase it already requires and assert the section contains `409`, `review_round_limit`, and `operator-decision: review-round-limit`.

## Verification design

Code runs each row through the checkpoint tool in this worktree with `--expected-source-sha` set to that row's commit. One isolated build and one filter per row. CP-1 is red only when create still returns a task. A passing CP-1 is a stub and does not count.

V-1. A declared round 4 writes no task and returns 409 `review_round_limit`. `C2152_declared_fourth_review_is_refused_and_writes_no_task`.

V-2. The decision line admits that create and records the warning. `C2152_operator_decision_token_admits_and_records_the_warning`.

V-3. Three Succeeded Reviews and no declared round refuse; a fresh card does not. `C1647_a_fourth_review_on_a_card_is_flagged_at_creation`.

V-4. Failed, Canceled, and Working do not count. `C1678_only_succeeded_reviews_count_toward_the_round_limit`.

V-5. A non-ASCII digit is undeclared, so the count refuses. `C2152_a_non_ascii_round_digit_is_undeclared_and_the_count_refuses`.

V-6. A colon-less round 4 refuses; a malformed round still creates. `C1676_a_colon_less_fourth_round_is_flagged_at_creation_and_a_malformed_one_still_creates`.

V-7. A fault in the guard query still creates. `C1647_a_round_guard_fault_still_creates_the_review`.

V-8. The decision line is only its own line. `C2152_the_decision_line_matches_only_its_own_line` (8 results). The existing `ReviewRoundsPolicyTests` methods stay green because `Evaluate` still returns a message containing the code, the round fact, and `next: decide`.

V-9. The owner text keeps the pinned round rules and names the 409. `C1647_review_rounds_owner_text_keeps_every_rule`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2152-red/` | red | `/*/Antiphon.Tests.Application/AgentTaskCardBindingTests/(C2152_declared_fourth_review_is_refused_and_writes_no_task*)\|(C2152_operator_decision_token_admits_and_records_the_warning*)` | V-1, V-2 red | red: 2 failed, 0 passed | 2 | 8 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2152-green/` | green | `/*/Antiphon.Tests.Application/AgentTaskCardBindingTests/(C2152_declared_fourth_review_is_refused_and_writes_no_task*)\|(C2152_operator_decision_token_admits_and_records_the_warning*)\|(C1647_a_fourth_review_on_a_card_is_flagged_at_creation*)\|(C1678_only_succeeded_reviews_count_toward_the_round_limit*)\|(C2152_a_non_ascii_round_digit_is_undeclared_and_the_count_refuses*)\|(C1676_a_colon_less_fourth_round_is_flagged_at_creation_and_a_malformed_one_still_creates*)\|(C1647_a_round_guard_fault_still_creates_the_review*)` | V-1..V-7 | 7 passed, 0 failed | 7 | 10 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2152-docs/` | docs | `/*/Antiphon.Tests.Application/ReviewRoundsPolicyTests/*` | V-8, V-9 | 38 passed, 0 failed | 38 | 8 |

CP-3's 38 results are the 30 results already in `ReviewRoundsPolicyTests` plus the 8 argument rows from S2. No method name in these filters is a prefix of another method in that class.

## Performance budget

Selection is the CP-1 pair, the seven CP-2 methods, and `ReviewRoundsPolicyTests` (38 results). Project is `tests/Antiphon.Tests` only. No sibling project, no AppHost, no production HTTP, no migration, no process spawn. CP-1 and CP-2 are `[Category("Integration")]` and use the existing `TestDbFixture`: one PostgreSQL container per session, started lazily, and one cloned database per test (`CreateIsolatedSchemaAsync`). The template is prepared once; a test does not start its own container. CP-3 is `[Category("Unit")]`: in-memory calls plus two file reads (the owner doc and the orchestrator skill). No per-test setup owner beyond that fixture. Teardown is the schema dispose and the test host.

This dispatch did not remeasure the rows. The compile sample cited by `docs/investigations/2026-11-30-dev-loop-speed.md` is about 217 seconds on that investigation's host, not a p95 and not this host. Schema-clone and test-body time are unmeasured. EstimatedMinutes 8, 10, and 8 are provisional: each is the compile sample plus a short body, rounded up, and under twice that sample. CP-1's receipt is the collection point for the compile and the two-test body. Do not raise CP-2 from a guess; raise it only from that receipt if the body exceeds the 10 minutes. Slot wait and BUILD SLOT time stay outside these minutes. The importer's derived row timeout is `max(15, 3 * estimate)` (24, 30, and 24 minutes). That 3x is the importer default, not the R5 budget. No test `[Timeout]` changes. A row or the three-row run that exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Record the checkpoint TRX, phase lines, and slot lines under each row's results root. The fixture's existing `TestTrace` spans cover container and clone. No new external-call span. Database time is the clone and the guard query; there is no HTTP and no CLI in these tests.

## Existing tests affected

No migration, public DTO, route, operation label, or remote script. `tests/impacted-classes.json` matches none of this diff: `AgentTaskService.cs` is not a `*Dispatch*.cs` statement-budget glob, and `ReviewRoundGuard.cs` is not under the persistence or dispatcher globs. The `contracts` row matches `server/**/Dtos/**`; D-3 does not edit a DTO, so `ContractSnapshotTests` stays out of the closed list.

The create-path callers of the guard are `AgentTaskService.CreateCoreAsync` and the two test classes above. `DelegationReviewAgentRunner` builds a Review-role request (`ReviewAgentSettings.Role` defaults to Review at `server/Application/Settings/ReviewAgentSettings.cs` line 157; the runner sets it at `DelegationReviewAgentRunner.cs` line 153) and does not set `Card`. It is checked only when binding resolves a card. An unbound reviewer stays on the null-card skip. No other test asserts `review_round_limit`.

## Risks

A card with several subjects refuses an undeclared Review once three Succeeded Reviews exist. The message tells the caller to declare the round when it is a new subject's round 1, 2, or 3. That is the same second form CARD-1647 already warned on, now a refusal.

A review-engine reviewer whose title or parent binds a card with three Succeeded Reviews, and whose brief declares no round, gets the same 409. Declare the round, or leave the reviewer unbound. Do not add an engine exemption.

A goal that pastes the decision line as its own line admits. The line is the operator's grant, including when a handoff child copies that goal. It is not an override flag, so `handoff_override_held` does not grow.

The query-fault path still admits. D-4 is the reason.

`origin/master` moved after the base. The guard file has no commit in that range. Code re-reads the cited lines if the branch is rebased before the edit.

## Restart and activation

The refusal runs in the server process that handles `POST /api/agent-tasks`. No database migration and no settings write. A master land does not restart the hosts. The refusal is in effect when the dispatching server is running this build, which is the existing restart after the change is on the rc that server tracks.

## CARD-2149 sequence

CARD-2149's plan is `docs/superpowers/plans/2026-12-09-card-2149-review-short-mode-plan.md` on `feat/card-task-3782ad51` (`58949c6e6`). It does not edit `ReviewRoundGuard`, `AgentTaskService`, `AgentTaskCardBindingTests`, or `ReviewRoundsPolicyTests`. It reads `DeclaredRound` and must keep seeing the same match. Do not change that regex.

Do not edit CARD-2149's files: `DelegationSettings.cs`, `CeilingHoldFacts`, the four `CeilingHoldFacts.Resolve` sites in `AgentTaskDispatcher.cs`, `TaskDeadlinePolicy.cs`, `ReviewShortModeTests.cs`, or `server/Bundles/stage-review.md`.

Both plans edit `docs/orchestration-loop.md` lines 912-939. CARD-2149 owns the round 2/3 brief template (lines 930-937) and the short-mode ceiling paragraph. CARD-2152 owns item 4's refusal sentence (line 924) and the replacement of the "flags a fourth round without refusing it" sentence (line 939). Whichever lands second keeps the other's sentences. Do not restore the warn-and-create sentence, and do not drop the short-mode template if it is already there.

Both would otherwise edit the `AGENTS.md` review-rounds bullet. This plan does not. That bullet already states the three-round cap and links the owner. CARD-2149 adds the short-mode clause there.

`AgentTaskService.CreateCoreAsync` is only this plan's edit (the block at lines 1476-1491). CARD-2149 cites `BindRequested` at line 1728 and does not edit it. The hunks are far enough apart to merge if that changes.

Code can proceed beside CARD-2149. The doc sentence is the only ordered part.

## Out of scope

Enforcing the diff or the blocker rubric in the server. The short-mode 60-minute ceiling (CARD-2149). Editing `stage-review.md`. A DTO field, a CLI switch, a migration, or a new column. Refusing an unbound Review. Treating a guard-query fault as a fourth round. Positive-control mutation.

## Architecture

The round rule already lives in `ReviewRoundGuard`, and the create decision already lives at its one call in `CreateCoreAsync`. This plan changes that decision from warning to refusal and adds the decision-line read on the same guard. No new seam, no layer move, and no second implementation. The warning remains the audit for an admitted token and for a query fault.
