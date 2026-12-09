# CARD-2149 Review short mode: 60-minute ceiling, blockers only

Base `d15cb34c1d0ab0424664fd24490bc29861cfd34b` (`origin/master` at plan time). No `CARD-2149` commit, no `ShortTimeoutMinutes`, and no `shortReview` source on that tip. Triage `0fc8c9c4` is confirmed on the ceiling path only: `DelegationSettings.RolePolicyEntry.TimeoutMinutes` is still 240, and `CeilingHoldFacts.Resolve` still stores that role value when create passed no ceiling.

Complexity S. One settings field, one pure predicate, one gated read at dispatch, the existing ceiling hold left in place, and the review-rounds brief. No schema, no route, no client bundle.

Runner-defaults revision 2 was read, and the session-runner list was read. These checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

## Decisions

D-1. Short mode is a Review whose stored goal declares round 2 or 3 and whose card already has a prior Review verdict of Found or Clean. `ReviewRoundGuard.DeclaredRound` is the parser (first `round N` / `round: N`, ASCII digits, the same match the round guard already uses). The prior verdict is the latest active `StageOutcome` with `CardId` equal to this task, `Stage == Review`, `StageTaskId` not null and not this task, and `Outcome` of `Found` or `Clean`. `StageOutcomeStore.ActiveQuery` drops superseded rows. Order by `RecordedAt` descending, then `Id` descending. `Unreported`, `Failed`, `Skipped`, a null card, a null `StageTaskId`, or no row leaves the task on the full ceiling. Round 4 is not short mode; refusing a fourth Review stays CARD-2152.

Rejected: shorten every Review by setting the role ceiling to 60. The comment on `RolePolicyEntry.TimeoutMinutes` (`server/Application/Settings/DelegationSettings.cs` lines 1228-1233) and `TaskDeadlinePolicyUnitTests.the_shipped_deadlines_are_the_measured_ones_and_the_ceiling_is_not_60` record that a global 60 killed real Succeeded work. Round 1 stays on 240.

Rejected: treat `VerificationRound` Final/Interim as the round number. That enum is the CARD-0544 ordinary-scope profile, not review round 2 or 3.

Rejected: shorten on the declared round with no prior verdict. A first review whose goal happens to say `round: 2` would then take the cap the 240 comment exists to prevent.

D-2. The short ceiling is a new `RolePolicyEntry.ShortTimeoutMinutes`, shipped at 60 on the Review entry only (`DelegationSettings.cs` line 413). Every other role ships 0. `CeilingHoldFacts.Resolve` reads ceilings in this order: a create-time `RequestedCeilingMinutes` (`CeilingHoldFacts.BindRequested`, called from `AgentTaskService.CreateAsync` at line 1728) wins and the source stays `requested`; otherwise short mode with `ShortTimeoutMinutes > 0` stores that value and source `shortReview`; otherwise the existing `TaskDeadlinePolicy.CeilingMinutes` path stores `rolePolicy` or `default`. `ShortTimeoutMinutes <= 0` uses the role ceiling, so an overlay that drops the new property stays at 240. `appsettings.json` `Delegation` (lines 372-406) has no `RolePolicy` section; the dictionary initializer is the shipped value, and the binder updates an existing entry.

Rejected: change `Review.TimeoutMinutes` from 240 to 60. That is the global ceiling the card's "do first" line names, and it is the edit D-1 refuses.

Rejected: clamp a requested ceiling down to 60. CARD-1610 makes an explicit create ceiling the operator override (`1..720` with a reason). A short-mode dispatch omits `ceilingMinutes` so the server applies 60.

Rejected: add the field to `RolePolicyRowDto`. `GET /api/role-policy` keeps showing `TimeoutMinutes` 240, which is the full-review ceiling (`RolePolicyReadService.cs` lines 69-77). After dispatch, `ceilingBudget.resolvedMinutes` / `resolvedSource` show 60 and `shortReview`. The CLI already prints `resolvedSource` as text.

D-3. Selection runs at dispatch, inside one helper used by all four `CeilingHoldFacts.Resolve` call sites (`AgentTaskDispatcher.cs` lines 6638, 7126, 9218, and 9477). The helper loads the prior verdict only when the task is Review, `RequestedCeilingMinutes` is null, and `DeclaredRound` is 2 or 3. Create stores the request and does not resolve. A relaunch or warm reuse that called `Resolve` without the helper would put a short review back on 240.

Rejected: rely on the orchestrator passing `--ceiling-minutes 60`. The measured miss is a short review that passes nothing and inherits 240.

D-4. When that ceiling fires, the existing hold/fail split stays. A Working session takes `HoldCeilingLockedAsync`: the task stays Working, the Held detail ends `next=decide` (`AgentTaskDispatcher.CeilingHold.cs` lines 71-74), and the parent question ends `next=decide` (`CeilingHoldFacts.DescribeAsync`, lines 131-134). `AgentTask.NextStage` is parsed from a settled report (`AgentTask.cs` lines 402-407) and stays null on the hold. A session that is not Working still fails through `FailAndNotifyAsync` (`AgentTaskDispatcher.cs` lines 4335-4350) with no stage block; the caller reads that failure as `next: decide`. The review brief tells the reviewer to stop new rosters and emit `next: decide` with the blockers already found. The orchestrator does not Extend a `shortReview` hold into a Final roster, a base replay, or a pre-fix replay. Continue stays the existing re-arm (another resolved 60 minutes, absolute cap 720) so a mid-turn reviewer can finish that block.

Rejected: fail a Working short review at 60 minutes. The hold exists so the session, and the blocker already in it, stays alive.

Rejected: a new Continue refusal. The brief is what stops the roster; Rearm already caps the total at 720.

D-5. The review-rounds brief in `docs/orchestration-loop.md` (lines 912-939) carries the short-mode contract for rounds 2 and 3. `AGENTS.md` gains one index clause on the existing review-rounds bullet. `server/Bundles/stage-review.md` stays as it is: 2581 characters against the 2600 cap (`InstructionBundleTests.each_stage_bundle_is_ascii_and_under_the_size_cap`), and `VerificationRoundInstructionTests` pins the Final-scope sentence on line 4. That sentence remains the round-1 profile. Short rounds follow the brief, which the bundle already says to follow.

## Ground truth

| Assumption | What the code does |
|---|---|
| Review `ceilingBudget` comes from role policy at 240 minutes | Review's `RolePolicy` entry sets level and in-flight only (line 413). `TimeoutMinutes` defaults to 240 (line 1235). `CeilingHoldFacts.Resolve` (lines 53-60) stores the request, else `TaskDeadlinePolicy.CeilingMinutes` (lines 130-133). |
| A 60-minute ceiling can replace that role value | The same property comment, the overdue-sweep comment (`AgentTaskDispatcher.cs` lines 4089-4094), and the unit pin at `TaskDeadlinePolicyUnitTests.cs` lines 114-126 say a global 60 killed real Succeeded work. `DefaultTimeoutMinutes` is also 240 (line 500). |
| Rounds 2 and 3 are already diff-only and, for round 3, blockers-only | That text is the brief template at `docs/orchestration-loop.md` lines 921-937. Nothing in `Resolve` reads the round. `ReviewRoundGuard` only warns on a fourth round. |
| The server can see the prior verdict | Settlement writes a `StageOutcome` when `task.Stage` is set (`AgentTaskReplyService.RecordDelegateStageOutcomeAsync`). `Found` and `Clean` come from the finding line. The round guard's card query returns Succeeded Review ids and does not read the outcome. |
| Hitting the ceiling produces a stage `next` | A Working breach holds and asks `next=decide` without settling. An idle breach fails the task. Neither path writes `NextStage`. |

## Short-mode contract

Mode at dispatch (D-1, D-3). Ceiling value from role policy, with the create path winning when it passed `ceilingMinutes` (D-2).

Round 2 and round 3 briefs replace the current round-2 sample at `docs/orchestration-loop.md` lines 930-937 with both rounds, each stating:

```
round: <2|3> of 3; stringency: short mode; diff only; blockers only (data loss, integrity, availability, secrets); no new attack classes
previous reviewed SHA: <full SHA from the previous round's evidence>
range: <previous reviewed SHA>..<full tip SHA>
scope: one red witness and one narrow row; no Final roster, no base replay, no pre-fix replay
ceiling: omit ceilingMinutes so dispatch resolves shortReview at 60 minutes; an explicit ceilingMinutes is an operator override
on the ceiling: stop new rosters and emit next: decide with the blockers already found. The hold's next=decide is that same choice. Do not Extend into a roster or a replay.
evidence: add reviewRound: <2|3> and reviewedRange: <range actually reviewed> to the review evidence block
```

Round 1 keeps the full ordinary profile and the 240-minute role ceiling. The paragraph under the numbered rules states that rounds 2 and 3 are this short mode, and that a `shortReview` ceiling hold is `next: decide` rather than permission to run the Final roster.

Comment updates, same fact, so the next edit of the global ceiling sees the exception: `RolePolicyEntry.TimeoutMinutes`, the overdue-sweep item at `AgentTaskDispatcher.cs` lines 4089-4094, and the two-clock summary at `TaskDeadlinePolicy.cs` lines 25-26. The existing unit pin stays green and unchanged.

## Slices

S1. Add `tests/Antiphon.Tests/Application/ReviewShortModeTests.cs`, `[Category("Unit")]`, namespace `Antiphon.Tests.Application`. Commit it red. The red method is `short_round_with_a_prior_verdict_resolves_60_shortReview`: a Review goal `round: 2 of 3`, prior `StageOutcomeKind.Found`, no requested ceiling, `Resolve` called with that prior. Today `Resolve` returns 240 and `rolePolicy`. The assertion is 60 and `shortReview`.

S2. `RolePolicyEntry.ShortTimeoutMinutes` and the Review initializer. Internal `ReviewShortMode` with `Applies(role, goal, prior)` and the resolve branch inside `CeilingHoldFacts.Resolve(task, settings, prior)`, the extra argument defaulting to null so current callers keep today's result. `ResolveCeilingAsync` on `AgentTaskDispatcher` performs the gated `ActiveQuery` and replaces the four direct `Resolve` calls. Update the three comments in D-5's list. Commit green.

S3. `docs/orchestration-loop.md` review-rounds section and the one `AGENTS.md` index clause. No checkpoint.

`ReviewShortModeTests` methods, six `[Test]` methods and no `[Arguments]` rows:

1. `shipped_review_timeout_stays_240_and_short_timeout_is_60` — Review `TimeoutMinutes` is 240, Review `ShortTimeoutMinutes` is 60, Code `TimeoutMinutes` is 240, Code `ShortTimeoutMinutes` is 0, `DefaultTimeoutMinutes` is 240.
2. `short_mode_matches_only_review_rounds_2_and_3_with_a_prior_verdict` — one method, one assertion per row: Review + `round: 2 of 3` + Found; Review + `round: 3 of 3` + Clean; Review + `REVIEW ROUND 2 OF 3` + Found; Review + `round: 1 of 3` + Found; Review + `round: 2 of 3` + null; Review + `round: 2 of 3` + Unreported; Review + `round: 4 of 3` + Found; Code + `round: 2 of 3` + Found; Review + `Review the change.` + Found. The first three apply. The rest do not.
3. `short_round_with_a_prior_verdict_resolves_60_shortReview` — the S1 red witness.
4. `explicit_create_ceiling_wins_on_a_short_round` — `BindRequested` of 90 with a reason, then `Resolve` with prior Found, expects 90 and `requested`.
5. `missing_prior_or_round_1_stays_on_role_policy` — round 2 with a null prior, and round 1 with Found, both resolve 240 and `rolePolicy`.
6. `short_timeout_of_zero_falls_back_to_the_role_ceiling` — Review `ShortTimeoutMinutes = 0`, round 2, prior Found, resolves 240 and `rolePolicy`.

## Verification design

Code runs CP-1 on the S1 commit and CP-2 on the S2 commit, each through the checkpoint tool in this worktree with `--expected-source-sha` set to that commit. Lane is Unit. One isolated build and one filter per row.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2149-red/` | red | `/*/Antiphon.Tests.Application/ReviewShortModeTests/short_round_with_a_prior_verdict_resolves_60_shortReview` | D-2 red witness | 1 failed, 0 passed | 1 | 8 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2149-green/` | green | `/*/Antiphon.Tests.Application/ReviewShortModeTests/*` | D-1, D-2, D-3 | 6 passed, 0 failed | 6 | 8 |

CP-1 is red only when the production resolve still returns the role ceiling. A passing CP-1 is a stub and does not count. S3 has no row.

## Performance budget

Selection is `ReviewShortModeTests` only: six Unit tests, one class, no sibling project, no AppHost, no container, no migration, no network, no process spawn. Each test constructs a `DelegationSettings` and calls the pure resolve path. There is no per-test setup owner and no shared fixture. Data preparation, host startup, and snapshot restore do not apply. Teardown is the test host.

The row cost is the `tests/Antiphon.Tests` compile. This dispatch did not remeasure it. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: about 217 seconds, about 176 seconds with analyzers off, on that investigation's host, not a p95. Execution of these six cases is in-memory and is treated as under one second. EstimatedMinutes 8 is about twice that 217-second sample. Provisional until CP-1 records a receipt. Slot wait and BUILD SLOT time stay outside the 8 minutes. The checkpoint importer's derived row timeout is `max(15, 3 * 8) = 24` minutes; that 3x is the importer default, and the R5 budget remains 8 minutes. No test `[Timeout]` changes. A row that exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Record the checkpoint TRX, phase lines, and slot lines under the row's results root. No external-call span.

## Existing tests affected

No migration, public DTO, route, operation label, or remote script. `tests/impacted-classes.json` still matches this diff because S2 edits `AgentTaskDispatcher.cs`:

- `statement-budgets`: `DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`
- `land-notification`: the classes listed on that row
- `dispatcher-ref-only-composition`: `PhoneHomeRollingRunnerTests`, `RefOnlyProductionCompositionTests`, `DelegationTestServicesTests`, `DelegationHarnessCensusTests`

Those rows stay out of the closed list. The new read runs only from `ResolveCeilingAsync`, and only for a Review goal that declares round 2 or 3 with no requested ceiling. The statement-budget seeds use goals `Count one young tick.` and `Stay Starting.`, which do not declare a round, and that method measures recovery ticks rather than the four claim/relaunch/reuse sites. Land notification and ref-only composition are untouched behavior. Code confirms the new helper is absent from the statement-budget path before calling the row unchanged. `TaskCeilingCreateBindingTests` goals are `c1610 s4a` and call `Resolve` without a prior, so they stay on `rolePolicy`. `TaskDeadlinePolicyUnitTests.the_shipped_deadlines_are_the_measured_ones_and_the_ceiling_is_not_60` stays as the global-240 pin.

## Risks

A card with two subjects can shorten a declared round-2 review because the prior verdict is card-scoped. `ReviewRoundGuard` already has that limit, and the declared round is required as well.

A Review that settled with `Stage` null has no `StageOutcome`, so the follow-up stays at 240. That is the fail-safe direction. The brief's omitted `ceilingMinutes` then does nothing until a Found or Clean row exists.

`resolvedSource` value `shortReview` is new text on an existing string column. No migration. Stubbed ceiling tests build their own JSON and do not read the server.

The hold still lets the delegate keep running until the parent answers. The brief's "stop new rosters" line is what cuts the 155 minutes of roster work inside the seat; the 60-minute hold is the backstop that asks `next: decide` when the seat reaches the ceiling anyway.

## Restart and activation

Dispatch reads the ceiling from the server process's `DelegationSettings`. No database migration and no settings write. The shipped default applies on the new binary. A master land does not restart the hosts. The short ceiling is in effect when the dispatching server is running this build, which is the existing restart after the change is on the rc that server tracks.

## Out of scope

CARD-2152's refusal of a fourth Review. Round 4 keeps the 240-minute ceiling and the current warning. Editing `stage-review.md`. Changing Continue, Extend, or the 720-minute cap. Failing a Working session at the short ceiling. Running Final rosters, base replays, or the impacted-class families above as proof of this card.
