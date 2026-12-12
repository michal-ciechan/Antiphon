# CARD-2230: template `units.ranked` asks the verify scorer chain

Task: Plan `a3f49dd1`. Branch: `feat/card-task-a3f49dd1`. Base and `origin/master` at plan time: `cd01c8c87261ffa585b17937a78a5d3a61777e8b`.
Investigate note: `a7e56c3cacc4af5cf036a2d18f80c64ed326cda7` (`docs/investigations/2026-12-10-card-2230-context-selection.md` on `origin/feat/card-task-73a7c8a9`).
Card: `a2e69ba1-1582-4b1d-8f8f-196c37810c20`, GitHub #107. Line numbers are that base. Code re-reads the named methods if a line moves.

This plan does not add or change a session that waits for input. Nothing here is released by a park deadline (CARD-1083).
Omit `--runner` and `--platform`. The card platform is already Any. Checkpoints run on the Linux runner mirror.

Code for this slice waits until CARD-2226 (`467d88ba-638a-429e-89b3-b5205d7eb7c4`) has landed. That Code task edits `files.changed()` in `ReviewStateTemplate.cs` (lines 235-236 on this base). This slice edits the `units.ranked` branch in the same file (lines 379-395) and does not edit `files.changed()`.

## Decisions

D-1. Implement point 1. `units.ranked` on a collated finding asks `Review:ContextSelection:Verify:Scorers` through the existing `ReviewVerifyUnits.ScoreAsync`. An empty scorer list, or a list with no `DecisionModel` entry, keeps today's template heuristic, records `template-heuristic`, and does not call `DecisionChain.DecideAsync`. Reason: `ScoreAsync` and `DecisionChain` already live in `Antiphon.Server.Application`. `ReviewVerifyUnits.cs` already takes a `DecisionChain` (lines 76 and 196). `DecisionChain.DecideAsync` (`DecisionChain.cs` lines 260-274) runs a prepared `DecisionRequest` and does not render a state template. `ScoreAsync` builds its state with `ReviewStateTemplate.UntrustedWithinBudget`. That is a string helper, not `BindCall`, so the template does not re-enter itself. No new project reference and no new type that both sides would own. Rejected: a second scorer implementation inside `RankAsync`. Rejected: calling the chain when `Scorers` is empty. The verify path treats an empty list as one heuristic scorer (`ReviewVerifyUnits.cs` line 127, `new()` whose `Kind` is `Heuristic`) and does not call the model.

D-2. Keep `Review:ContextSelection:Splitters:TreeSitterEnabled` false. Docs only. No Python `ast` splitter in this slice. See Decisions for the operator.

D-3. Keep `Review:ContextSelection:Verify:Mode` at `Diff`. Docs only. See Decisions for the operator.

D-4. The decision call uses the `CancellationToken` passed into `TryBuildAsync`, not the 10-second render token. File reads inside `RankAsync` stay on the render token (`ReviewStateTemplate.cs` lines 152-154 and 530-532). A configured model call is the chain's own latency. Putting it on the render token would throw `TimeoutException` ("exceeded its render deadline") for a call the card measured at about 0.6 seconds and that can be slower. When D-1's guard skips the call, the render deadline is unchanged. Rejected: raising the 10-second deadline for every template.

D-5. A check id, with no collated finding, does not ask the chain. `ScoreAsync` requires a `FindingCandidate` (file, line, title, body, anchor). The template returns the heuristic ranking and `template-heuristic`. Rejected: inventing a finding from the check text.

D-6. `ReviewSelectionSteps.CheckEvidenceAsync` (lines 657-665) keeps calling `RankAsync` with no scoring argument. Per-check pack evidence stays on the template heuristic. `UnitsPerCheck` is the experimental pack mode (`getting-started.md` lines 3423-3432 and 4019-4056). This slice does not add model spend to it. Rejected: scoring inside every `RankAsync` call.

D-7. The anchor unit stays first, including when the model scored a different unit higher. Then model-scored units, highest score first, then units the model could not score, by the template heuristic, with `Unscored` true. Path and source order still break ties. Packing, `top`, the path glob, `kind`, `tests`, the budget, and the oversized-anchor window stay as they are. Rejected: letting the model score outrank the anchor. `Ranked_template_pins_the_finding_and_applies_unit_filters` pins the anchor at `top` 1.

D-8. The recorded scorer is `decision-model:` plus the entry's `Chain` (the settings default is `context-relevance`) when that entry scored at least one unit. Otherwise it stays `template-heuristic`. `Fallback` and `UnscoredUnits` on the existing `ReviewFindingContext` carry the same abandoned-scorer text verify already stores. No new public property. A `Heuristic` entry ends the chain and uses the template heuristic, matching verify, which breaks on the first scorer that ranks (`ReviewVerifyUnits.cs` lines 131-171). A later `DecisionModel` entry is not asked. Rejected: renaming the heuristic record to `heuristic`. Existing template receipts and the pin test say `template-heuristic`.

D-9. `ScoreAsync`'s `NodeUsage` is added to the node that rendered the template. `TryBuildAsync` and `BuildAsync` gain an optional `List<NodeUsage>?` the caller passes. Verify adds it beside `selectionUsage` (`ReviewReviewSteps.cs` lines 909 and 1053-1057). Categorise adds it beside `NodeUsage.From(decided)` (`ReviewIntakeSteps.cs` line 162). Select adds it beside the select `usage` (`ReviewSelectionSteps.cs` lines 151 and 233). Packs passes it on the `NodeResult` that today omits usage (line 524). The preview endpoint passes nothing. Rejected: a field on `ReviewWalk`. One walk renders categorise, select, packs, and verify, so a sticky field would be attributed twice or to the wrong node.

D-10. Do not edit the body of `ScoreAsync`, `BuildAsync`'s verify scorer loop, `CheckEvidenceAsync`, `files.changed()`, `AntiphonComposition.cs`, or `ReviewContextSelectionSettings` defaults.

## Decisions for the operator

Keep both defaults. This slice does not change them.

| Switch | Value this plan leaves in code | Set it to |
|---|---|---|
| `Review:ContextSelection:Verify:Mode` | `Diff` (`ReviewVerifyContextMode` default, `ReviewContextSelectionSettings.cs` lines 20 and 28) | `Units` |
| `Review:ContextSelection:Splitters:TreeSitterEnabled` | `false` (line 49). The splitter is registered only when the configuration value is true (`AntiphonComposition.cs` lines 311-312) | `true` |
| `Review:ContextSelection:Verify:Scorers` | empty array (line 31). Empty means the heuristic, and no decision call, on both verify and `units.ranked` | a `DecisionModel` entry, chain `context-relevance` unless named otherwise |

Evidence looked at, and why it does not justify a flip:

- `docs/features/012-review-engine/getting-started.md` lines 3379-3404, 3423-3432, 3472-3481, and 4019-4056. Mode `Diff` and `TreeSitterEnabled` false are the documented defaults. Pack comparison tells the operator to run the same suite in `Diff` and `UnitsPerCheck` and compare recall, noise, and cost before adopting the experimental mode. No result of that comparison is stored.
- `docs/features/012-review-engine/design.md` lines 659-665. Unit scoring needs head files and a model, so the shared pack prefix does not use it.
- No `appsettings*.json` binds `Review:ContextSelection`. The investigate note records that no checked-in configuration sets the section.
- No checked-in `pack-comparison.json`, `shared.json`, or `units-per-check.json`.
- The card text from `scripts/antiphon card get CARD-2230 --board Antiphon`. Its golden-set table says the diff window held 55% of needed units (all of them for 20% of findings) at 6,000 tokens, the heuristic 70% / 41% at 4,000, and a System One noul question 95% / 83% at 4,000. It prices that question at about $0.0035 per finding, 2.6 batched calls, and 0.6 seconds. The end effect on 29 findings was 25 correct with today's window and 25 to 28 with unit context, and the card says the sample is too small to rank the unit variants. Those figures are the proposal on the card. They are not a repo eval artifact captured after the code landed.
- `TreeSitterReviewUnitSplitter.cs` lines 8-9 and 20-40. The native parse is synchronous and cannot be cancelled. A file over 1,000,000 characters, a syntax error, or a missing native library returns no spans. Grammars are Python, C, and C++ (lines 75-80), not a Python `ast` module. The card's sketch said `python: ast`. The landed splitter is tree-sitter behind the flag.

`Mode: Units` with an empty scorer list would change every default verify prompt and would not spend model money. The landed default is still `Diff`, the end-effect sample is the card's own "too small" note, and there is no post-land eval in the repo. Leave the switch for the operator. The same holds for loading the native parser by default.

Point 1 does not flip a default. With `Scorers` empty, `units.ranked` does not call the model. A `DecisionModel` entry is the operator opting into the cost the verify path already charges when `Mode` is `Units`.

## Ground truth

| What the card assumes | What the code does | What this plan does |
|---|---|---|
| `units.ranked` scores with the scorer chain | `ReviewStateTemplate.cs` lines 392-395 call `RankAsync` and store `template-heuristic`. `ReviewVerifyUnits.Ranking.cs` lines 27-65 score with identifiers, triggers, changed lines, and file class. They do not call `DecisionChain` | D-1. Ask `Verify:Scorers` for a collated finding. Heuristic, and no `DecideAsync`, otherwise |
| Python units come from `ast` | No `ast` splitter. `.py` / `.pyi` use tree-sitter when `TreeSitterEnabled` is true (`TreeSitterReviewUnitSplitter.cs` lines 75-77). Otherwise paragraphs | D-2. Keep the flag false. Document the switch. Do not add an `ast` splitter |
| C/C++ tree-sitter runs | Same flag, default false. Grammars at lines 78-80. `.h` uses C++ | D-2. Keep the flag false. Document the switch |
| Verify mode can be `units` or `diff` | The enum default is `Diff` (`ReviewContextSelectionSettings.cs` lines 20 and 28). Verify builds units only when there is no verify template and `Mode` is `Units` (`ReviewReviewSteps.cs` lines 910-923) | D-3. Keep `Diff`. Document the switch |
| The relevance chain is cheap enough to be the default | The card's $0.0035 / 0.6 s figure is not checked in as an eval. Empty `Scorers` avoids the call | D-1 guard. No call unless a `DecisionModel` scorer is configured |
| Packs use the same ranking | `CheckEvidenceAsync` calls the same `RankAsync` | D-6. That call stays heuristic |

Existing tests affected for a migration, a public DTO or route, an operation label, a remote script function, or a statement budget: none. `ReviewFindingContext.Fallback` and `UnscoredUnits` already exist (`ReviewVerifyUnits.cs` lines 19-28). No new public member. The CARD-1782 impacted-classes rows are not part of this slice's Code or Review run.

## Architecture

Local. The preserved behavior is: empty or heuristic-only `Scorers` do not call `DecisionChain`; `CheckEvidenceAsync` stays heuristic; verify's `BuildAsync` loop is untouched; the anchor stays pinned. The canonical implementation is `ScoreAsync`. The template calls it. Deletion test: not a new seam. Removing the optional scoring argument leaves `RankAsync` as it is today.

## Slice 1 — red witness

New tests on `ReviewVerifyUnitsTests` (`tests/Antiphon.Tests/Review/ReviewVerifyUnitsTests.cs`, namespace `Antiphon.Tests.Review`, category Unit). No production edit in this commit. `VerifyWorld` already accepts `scorers`, `decisions`, and `decisionModel`.

`Ranked_template_asks_configured_context_relevance_chain`. One parameterless method. A verify template is `{{ units.ranked("C1", 1000, {"pool":"changed-files"}) }}`. `Scorers` is one `DecisionModel` entry (chain left at `context-relevance`). The decision model answers every question with noul yes at probability 0.95 (score 950 via `ReadScore`). The finding is the world's default `C1` ("Release timing"). Assert, in this order:

1. `ranked.Scorer.ShouldBe("decision-model:context-relevance");`
2. The model's request queue is not empty, and the request state contains `Release timing`.
3. Every selected unit's `Score` is 950, the anchor is still first, and `Fallback` is null.
4. `result.Usage.InputTokens` is greater than the scripted verifier completion's 500 input tokens (`ScriptedCompletions` returns `DecisionUsage(500, 50)`).

On this base, assertion 1 fails and is the red witness. Shouldly reports that `ranked.Scorer` should be `decision-model:context-relevance` but was `template-heuristic`. TUnit stops there, so assertions 2-4 are not reached until a partial fix. A change that only rewrites the stored label fails assertion 2. A change that calls the chain and drops the usage fails assertion 4.

The red run is this method through the build slot, before the production edit, and it is not a checkpoint row. The checkpoint tool's closed run is the green row after slice 2. Command, from the worktree, native output, no `-o`:

```sh
scripts/antiphon build-slot --label c2230-red -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewVerifyUnitsTests/Ranked_template_asks_configured_context_relevance_chain' --report-trx --report-trx-filename c2230-red.trx --results-directory .antiphon/c2230-red
```

Expect 1 executed, 1 failed, 0 skipped, at assertion 1.

Also commit, still red only for the first method:

- `Ranked_template_skips_decision_calls_without_a_decision_model_scorer` with `[Arguments(false)]` and `[Arguments(true)]`. False uses the default empty `Scorers`. True sets one `Heuristic` entry. Both assert `template-heuristic` and an empty decision-request queue. These pass on this base and must pass after slice 2.
- `Ranked_template_uses_heuristic_after_abandoned_decision_scorer`. A `DecisionModel` entry whose model refuses every question. Assert the request queue is not empty, the scorer is `template-heuristic`, and `Fallback` contains `no readable score`. Passes only after slice 2. On this base the queue stays empty, so this method is red too. That is accepted: slice 1's witness is assertion 1 of the first method. Do not loosen this method to go green early.
- `Ranked_template_check_id_skips_the_decision_chain`. Template `{{ units.ranked("lease", 256) }}` with a check file for `lease` and no candidate `lease`. A `DecisionModel` scorer is configured. Assert `template-heuristic` and an empty request queue. Same timing as the abandon method.

## Slice 2 — call the chain, document the switches

Wait for CARD-2226 to land, then re-read `ReviewStateTemplate.cs` before editing. Touch only:

- `BindCall`'s `units.ranked` branch, `ReviewStateTemplate.cs` lines 379-395. Do not edit the `files.changed()` handler at lines 235-236.
- The optional usage list on `TryBuildAsync` (line 148) and `BuildAsync` (line 22).
- `ReviewVerifyUnits.Ranking.cs`: `ReviewRankedContext` gains init-only `Scorer` (default `template-heuristic`), `Fallback`, `UnscoredUnits`, and `Usage`. `RankAsync` gains an optional scoring argument after `quoted`. Null, or no `DecisionModel` entry, is today's method. Otherwise, after the candidate list exists (lines 34-66) and before the pack loop (line 81), call `ScoreAsync` on those candidates in scorer order. Do not score units the path, kind, or tests filter already dropped. Map scores back in D-7's order. Set `Unscored` on a selected unit the model did not score.
- The four usage folds in D-9. `CheckEvidenceAsync` stays a `RankAsync` call with no scoring argument.
- `docs/features/012-review-engine/getting-started.md`. In the context-selection paragraphs (lines 3379-3404), state the three switches and the values in the operator table, in that section, including that empty `Scorers` means the heuristic and no decision call. State that Python structural units are the tree-sitter grammar behind `TreeSitterEnabled`, and that there is no `ast` splitter and no per-language splitter setting. On the `units.ranked` bullet (lines 3472-3481), state D-1, D-5, and D-8 in one sentence each. Do not edit the `files.changed()` lines (3440 and 3446). CARD-2226 owns that sentence.

Leave unchanged: `ReviewVerifyUnits.ScoreAsync`, `ReviewVerifyUnits.BuildAsync`, `ReviewContextSelectionSettings` defaults, `AntiphonComposition.cs`, `TreeSitterReviewUnitSplitter.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, and `ReviewCheck*` / `FileConventions`.

## Mutation pack

Method-scoped, after land, on the bound pack. Each PC is one `/*/*/ReviewVerifyUnitsTests/<method>` filter. Restore the source before the next PC.

| PC | Mutation | Method | Expected red assertion |
|---|---|---|---|
| PC-1 | Store `template-heuristic` even after `ScoreAsync` returns scores | `Ranked_template_asks_configured_context_relevance_chain` | `ranked.Scorer` should be `decision-model:context-relevance` but was `template-heuristic` |
| PC-2 | Call `ScoreAsync` when `Scorers` is empty | `Ranked_template_skips_decision_calls_without_a_decision_model_scorer` | both argument rows: the request queue is not empty |
| PC-3 | Rethrow a refused decision answer instead of keeping the heuristic | `Ranked_template_uses_heuristic_after_abandoned_decision_scorer` | the method throws, or `Scorer` is not `template-heuristic` |
| PC-4 | Call `ScoreAsync` for a check id with no finding | `Ranked_template_check_id_skips_the_decision_chain` | the request queue is not empty |

No shard. Four rows, different methods, one worktree.

## Restart and migration

No EF migration. No appsettings change. No default change, so a process restart does not switch verify to units, does not load the native splitter, and does not spend on `units.ranked` until an operator sets a `DecisionModel` scorer and a template calls `units.ranked` with a collated finding id. The new binary is what a restart picks up. Do not restart as part of this slice.

## Performance budget

Selection: one `Antiphon.Tests` row, the ten methods in the checkpoint table, category Unit. No downstream project. `ReviewVerifyUnitsTests` is the changed class. The row is the methods this slice adds or whose packed text `RankAsync` can change, plus the defaults pin. The rest of that class goes through `BuildAsync` or the verifier and stays on nightly and rc.

TestDesign ran zero builds and zero tests. There is no measured p95 for this filter at `7d51990bb618cf4b2912cf4c7a3818a30c5be5bc`. The plan's 8 minutes was a provisional body allowance (CARD-1404) and is below the build this row includes. The replacement is the stated derivation in Verification design: `EstimatedMinutes` 14. The row is not over 30 minutes, so no Debug task. No new `[Timeout]`. The checkpoint total stays the tool default `max(30, 2*sum+10)`, which is 38 for this one row. That default is not a measured 2x p95. No `totalTimeoutOverrideReason`.

Phases: no container, database, migration, snapshot, or host startup. The test body is `VerifyWorld` (one `ServiceCollection` per test, the existing fixture, not shared). External calls are the scripted decision and completion models, in process, no HTTP. The four language argument rows of `Ranked_template_uses_language_units_and_discovers_related_files` load the tree-sitter parser, as they do today. Build time and build-slot wait are recorded apart from the test body. The row receipt is the checkpoint `report.json` and TRX under the row's results directory. Repeat-proof: none.

### Cost

Ordinary Code floor is 14 minutes, the `EstimatedMinutes` column. `--expect-about` for Code is that plus authoring. The derivation and the PC floor are in Verification design.

## Verification design

Appended by TestDesign. Decisions D-1 through D-10 and the slice file list are unchanged. This section is the ordinary scope. The file has one `### Checkpoints` heading, the table at the end of this section. TestDesign ran zero builds, zero tests, and zero positive controls.

Code waits until CARD-2226 (`467d88ba-638a-429e-89b3-b5205d7eb7c4`, commit `14722d2ed` on `origin/feat/card-task-467d88ba`, in Review) has landed. Both tasks edit `ReviewStateTemplate.cs`. This slice still edits only the `units.ranked` branch and the optional usage list. It does not edit `files.changed()`.

### Inspection

- `ReviewStateTemplate.TryBuildAsync` 148–158 creates the 10-second `renderToken`. The `units.ranked` branch 379–397 calls `RankAsync` with that token and, when `candidate` is not null and units exist, records `template-heuristic` at line 395. The catch at 530–532 rewrites `OperationCanceledException` as `TimeoutException` ("exceeded its render deadline") only when the caller token is still live and `renderToken` is cancelled. | V-1, V-4, V-6, G-1, G-4, G-8, G-9
- `ReviewVerifyUnits.Ranking.cs` `RankAsync` 16–114. Heuristic scores only. No `DecisionChain`. | V-1, R-1, R-2, R-3, G-11
- `ReviewVerifyUnits.ScoreAsync` 196–297 and the verify `BuildAsync` loop 127–171. A refused or unreadable answer sets `no readable score`. `DecisionChainException` other than too-large becomes `failure` and a null score map. This slice does not edit either method. | V-3, G-6, G-7. Exclusion for the body of `ScoreAsync`
- `DecisionChain.DecideAsync` 260–274. Provider timeout becomes `DecisionProviderException` (`Timeout`) at 470–476, the entry returns null, and no usable entry throws `DecisionChainException` at 410–414 whose message contains `timeout` via `SummarizeCalls`. `DecisionOptions.CallerCancellationToken` is the `ct` `DecideAsync` received (454). The model method's own token is the per-attempt budget token. | V-3, V-6, G-7, G-9
- `ReviewReviewSteps` 903–924 builds the verify template and, when that template returns text, does not call `BuildAsync`. Usage is folded at 1053–1057. | V-1, G-10
- `ReviewSelectionSteps.CheckEvidenceAsync` 657–665 calls `RankAsync` with no scoring argument. Packs return `NodeResult.Ok` at 524 with no usage argument. | V-5, G-5
- `ReviewIntakeSteps` 138–162 and `ReviewSelectionSteps` 159–172 and 233. Same optional usage list, verify template only in this row. | G-10 reachability
- `ReviewContextSelectionSettings` 26–31 (`Mode` default `Diff`, `Scorers` default empty) and 46–49 (`TreeSitterEnabled` default false). `AntiphonComposition` 311–312 registers the native splitter only when the configuration value is true. | V-7, G-12, G-13, G-14
- `ReviewVerifyUnitsTests` line 23 is `[Category("Unit")]`. Pin 826–847, language 849–891 (four arguments), text 893–925 (four arguments), packs 927–997. `VerifyWorld` 999–1056 accepts `scorers`, `decisions`, and `decisionModel`, and constructs its own `ScriptedDecisions` when the test does not pass one. | R-1, R-2, R-3, V-5
- `ScriptedDecisions.DecideAsync` 638–643 answers only scripted question names and enqueues first. `ScriptedCompletions` 748 returns `DecisionUsage(500, 50)` and cost `0.001m`. | V-1, V-2
- `tests/impacted-classes.json`. No row matches `ReviewStateTemplate.cs`, `ReviewVerifyUnits.cs`, `ReviewVerifyUnits.Ranking.cs`, or `ReviewContextSelectionSettings.cs`. | Exclusion. CARD-1782 none
- `docs/testing-and-build.md` checkpoint schema and `docs/test-performance-standards.md` R5 and R10. `docs/investigations/2026-11-30-dev-loop-speed.md` build census. | The checkpoint table and Cost
- Card CARD-2230 (`a2e69ba1-1582-4b1d-8f8f-196c37810c20`). The proposal's scorer chain, pinned anchor, and per-check pack note are D-1, D-6, and D-7. | V-1, V-5, G-11

### Delivery inventory

No new queue, outbox, session input, or `UserPrompt` transcript. Producer: the verify template's `units.ranked` branch, awaited inside `TryBuildAsync`, on the caller token for the decision and on `renderToken` for file reads. Destination: `DecisionChain.DecideAsync`, then the verify node's `ContextSelections` and `NodeUsage`. Persistence boundary: the node result of that verify call. There is no crash recovery and no enqueue to fail.

Observable receipt is in the same process, before `VerifyAsync` returns: the recording model's `DecideAsync` count, and `result.Usage` together with `VerifyOutput.ContextSelections`. The substitute is declared. `VerifyWorld`'s in-process `DecisionChain` and `decisionModel` stand in for the configured `context-relevance` provider. Busy, already-eligible, and enqueue-failure cases do not apply. A request that only reaches `ScriptedCompletions` is the verifier completion, not the scorer chain.

### Proves it works now

Shared recipe. All ten methods are on `ReviewVerifyUnitsTests`, namespace `Antiphon.Tests.Review`, `[Category("Unit")]` from the class. No `[Category("Integration")]`, no `[Category("Slow")]`, no `[NotInParallel]`. One `VerifyWorld` per case. The decision double is a private `IDecisionModel` passed as `decisionModel`. `Serves` returns true. `DecideAsync` increments `Count` on entry, then answers. `Yes` answers every question noul yes at probability 0.95 (`ReadScore` 950) with `DecisionUsage(100 * questionCount, 0)` and cost `0.0001m * questionCount`. `Refuse` enqueues and returns no answers. `Timeout` throws `DecisionProviderException(DecisionFailureKind.Timeout, "No answer within 1s.")` with `PublicDiagnostic` set to that message. Tests read `options.CallerCancellationToken`, which is internal and visible to this assembly. They do not read the method's `CancellationToken`: that is the budget token `TryEntryAsync` disposes before `VerifyAsync` returns.

`world.VerifyAsync()` drops `NodeResult`. Cases that read usage or pass a token call `ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), token)`.

These methods do not exist at `7d51990bb618cf4b2912cf4c7a3818a30c5be5bc`. Binding required after Code. Classification of every row: Unit. The new methods are `higher-tier-required`, reason `binding-missing`, until the binder records file, span, preimage, and the assertion text.

Red witness, confirmed by reading and not by running. Line 395 stores the literal `template-heuristic`. `RankAsync` never calls `DecisionChain`. Assertion 1 of V-1 fails. Shouldly reports that `ranked.Scorer` should be `decision-model:context-relevance` but was `template-heuristic`. TUnit stops, so later assertions are not the witness. The red command in Slice 1 stays an unlisted build-slot run, with that reason. It is not a checkpoint row.

- V-1: `Ranked_template_asks_configured_context_relevance_chain`. Variant: one `DecisionModel` scorer, chain left at `context-relevance`, `Yes` model, template `{{ units.ranked("C1", 1000, {"pool":"changed-files"}) }}`. Case: the default `C1` finding ("Release timing"), with the pin test's head texts for `Lease.cs` and `Caller.cs` so an anchor unit exists and `Caller.cs` sorts before `Lease.cs`. Oracle, in this order: `ranked.Scorer.ShouldBe("decision-model:context-relevance")`; `Count` is greater than 0 and the request state contains `Release timing`; every selected unit's `Score` is 950, `Units.Count` is greater than 1, `Units[0].Anchor` is true, and `Fallback` is null; `result.Usage.InputTokens` is `500 + 100 * questionCount`, `OutputTokens` is 50, `CostUsd` is `0.001m + 0.0001m * questionCount`, and `Calls` whose `Chain` is `context-relevance` equals `Count`. `questionCount` is the sum of `Questions.Count` on the recorded requests. Reachability: empty `FileContents` yield no units, and a default `ScriptedDecisions` refuses unscripted names, so assertion 3 is unreachable without the seed and the `Yes` model. The exact sum is the plan's "greater than 500" tightened so a second fold fails. Unfixed red at assertion 1. Classification: Unit. One executed result.
- V-2: `Ranked_template_skips_decision_calls_without_a_decision_model_scorer`. Variant: `[Arguments(false)]` is the default empty `Scorers`; `[Arguments(true)]` is one `Heuristic` entry. `Yes` model, same template and seed as V-1. Case: one render per row. Oracle, both rows: `Scorer` is `template-heuristic`, and `Count.ShouldBe(0)`. That count is the `DecisionChain.DecideAsync` call count: the model increments on entry, and this fixture's `context-relevance` chain reaches it. Reachability: both rows pass on this base and after slice 2. Classification: Unit. Two executed results.
- V-3: `Ranked_template_uses_heuristic_after_abandoned_decision_scorer`. Variant: one `DecisionModel` entry. Case: two worlds in this one method, refusal first, then timeout. Do not add `[Arguments]`. Refusal uses `Refuse`. Timeout uses `Timeout`. Oracle, each world: `VerifyAsync` returns a `VerifyOutput`, `Scorer` is `template-heuristic`, and the render does not throw. Refusal: `Count` is greater than 0 and `Fallback` contains `no readable score`. Timeout: `Count` is 1 and `Fallback` contains `timeout`. Reachability: on this base the model is never entered, so the refusal world's `Count` assertion is red. Classification: Unit. One executed result.
- V-4: `Ranked_template_check_id_skips_the_decision_chain`. Variant: `DecisionModel` scorer, `Yes` model, template `{{ units.ranked("lease", 256) }}`, a `lease` check file, and the default candidate `C1` so no candidate id is `lease`. Seed `Lease.cs` as in the pin test. Case: one render. Oracle: `Count.ShouldBe(0)`; the review-context body contains `score=` and `Lease.Release`; every `ContextSelections` scorer, when any exist, is `template-heuristic`. Reachability: line 394 records a selection only when `candidate` is not null. D-5 does not invent a finding, so this path may record none. The call count is the spend pin. Passes on this base. Classification: Unit. One executed result.
- V-5: `Ranked_pack_evidence_stays_on_the_template_heuristic`. Variant: `DecisionModel` scorer, `Yes` model, `ReviewPackContextMode.UnitsPerCheck`, one check file and one head file with a member, non-null scope into `ComposePackAsync` (the packs test at 960–971). Case: one pack. Oracle: `Count.ShouldBe(0)`, and the pack content contains `Ranked head units` and the member name. Reachability: a null scope skips `CheckEvidenceAsync`, so the scope is non-null. Passes on this base. Classification: Unit. One executed result.
- V-6: `Ranked_template_honours_the_caller_cancellation_token`. Variant: `DecisionModel` scorer. Case: two phases, one method. First, `VerifyAsync` with an already-cancelled caller token. Oracle: `OperationCanceledException`, and the exception is not `TimeoutException`. Second, a blocked decision on a live token. After the model is entered, cancel the caller. Oracle: the captured token is cancelled, `ObservedCancellation` has completed, and the render throws `OperationCanceledException`, not `TimeoutException`. Reachability: the catch leaves a cancelled caller as `OperationCanceledException`. The section token stays linked for that in-flight cancel. A finished decision disposes the link when `RankAsync` returns, so a cancel after the render returns is not the oracle. Classification: Unit. One executed result.
- Dispose witness: `Ranked_template_disposes_the_section_token_after_the_decision`. The seam is `CancellationTokenSource._registrations`: `CreateLinkedTokenSource` leaves one callback until `Dispose`. Phase one, a finished decision: the caller source has 0 callbacks and the state contains `score=950`. Phase two, a check id and no candidate: 0 callbacks, `score=`, and `Count` is 0. Phase three, empty scorers: 0 callbacks, `score=`, and `Count` is 0. Phase four, a decision that registers only after release: after the render deadline returns and before release, the caller source has 1 callback, the captured token is cancelled, and its source is not disposed. The render token's source is already disposed, which is how passing that token fails this phase. After release, the late `Register` observes the cancellation, then the caller source returns to 0 callbacks and the captured source is disposed. Fallback contains `render deadline` and usage stays empty. Classification: Unit. One executed result.
- V-7: `Context_selection_defaults_stay_diff_and_tree_sitter_off`. Variant: `new ReviewContextSelectionSettings()`, no host. Case: one execution. Oracle, in this order: `Verify.Mode` is `Diff`; `Splitters.TreeSitterEnabled` is false; `Verify.Scorers` is empty. Reachability: these are the property defaults. The composition line reads configuration, and no checked-in file binds the section. Passes on this base. Classification: Unit. One executed result.

### Guards the regression

- R-1: `Ranked_template_pins_the_finding_and_applies_unit_filters` stays unedited. Decisive assertion already in the file: `ranked.Scorer.ShouldBe("template-heuristic")` and the single unit's `Anchor` is true (839–840). Classification: Unit. One executed result.
- R-2: `Ranked_template_uses_language_units_and_discovers_related_files` stays unedited. Four argument rows. `treeSitterEnabled: true` is explicit, so the default false does not change them. The anchor unit stays first (887–888). Classification: Unit. Four executed results.
- R-3: `Ranked_template_uses_text_splitters_and_declared_related_globs` stays unedited. Four argument rows. The anchor unit stays first (923). Classification: Unit. Four executed results.

### Guard inventory

Sixteen safety-critical guards. Each maps to one PC. guards=16, mapped=16, missing=0, duplicate PC maps=0.

| ID | Decision and guard | V/R | Control |
|---|---|---|---|
| G-1 | D-1, D-8. A collated finding with a `DecisionModel` scorer records `decision-model:context-relevance` after `ScoreAsync` returns scores. | V-1 | PC-1 |
| G-2 | D-1. Empty `Scorers` keep `template-heuristic`. The `DecideAsync` count is 0. | V-2 false row | PC-2 |
| G-3 | D-1, D-8. A `Heuristic` entry, with no `DecisionModel` entry, keeps `template-heuristic`. The `DecideAsync` count is 0. | V-2 true row | PC-3 |
| G-4 | D-5. A check id with no collated finding keeps the heuristic. The `DecideAsync` count is 0. | V-4 | PC-4 |
| G-5 | D-6. `CheckEvidenceAsync` keeps the heuristic when a `DecisionModel` scorer is configured. The `DecideAsync` count is 0. | V-5 | PC-5 |
| G-6 | D-8. A refused decision answer keeps `template-heuristic` and `Fallback` contains `no readable score`. The render returns. | V-3 | PC-6 |
| G-7 | D-8. A provider timeout keeps `template-heuristic` and `Fallback` contains `timeout`. The render returns. | V-3 | PC-7 |
| G-8 | D-4. A cancelled caller token propagates `OperationCanceledException`. It is not the render-deadline `TimeoutException`. | V-6 | PC-8 |
| G-9 | D-4. After the render deadline returns and before the abandoned decision completes, the captured token's source is still alive. The render token's source is already disposed. | dispose witness | PC-9 |
| G-10 | D-9. The rendering verify node records the verifier usage plus the scorer usage once. | V-1 | PC-10 |
| G-11 | D-7. With equal model scores, the anchor unit stays first ahead of a path that sorts before the anchor file. | V-1 | PC-11 |
| G-12 | D-3. `Verify.Mode` defaults to `Diff`. | V-7 | PC-12 |
| G-13 | D-2. `TreeSitterEnabled` defaults to false. | V-7 | PC-13 |
| G-14 | D-1. `Verify.Scorers` defaults to empty. | V-7 | PC-14 |
| G-15 | A finished decision disposes the section token when `RankAsync` returns. The caller source has no leftover registration. | dispose witness | PC-15 |
| G-16 | The deadline path disposes the section token from the `ForgetAbandoned` continuation after the decision task completes. | dispose witness | PC-16 |

### Positive controls

Code runs V/R only. Review judges this pack before land. SourceLanding Mutation runs it after land, on the fix commit, after CP-1 is green. One compiling defect, one method filter, then restore before the next. The checkpoint filter is not a mutation filter. Zero tests or a build failure is not red. Post-land cycle: break, red, restore, green.

The Mutation pack table earlier in this plan is the original four rows. This table is the closed pack. PC-2 is sharpened to the empty-list row only. The heuristic-only row is PC-3, because a mutation that calls only when `Scorers` is empty leaves that row green. PC-1, PC-4, and the refusal half of the old PC-3 stay, renumbered where the rows below say.

Payloads for the new methods are unbound at `7d51990bb618cf4b2912cf4c7a3818a30c5be5bc`. Binding required after Code.

| PC | Compiling defect and reachability | Exact method and red assertion |
|---|---|---|
| PC-1 | Break G-1. After `ScoreAsync` returns scores, still store `template-heuristic`. | `Ranked_template_asks_configured_context_relevance_chain`. `Scorer` should be `decision-model:context-relevance` but was `template-heuristic`. |
| PC-2 | Break G-2. When `Scorers` is empty, call `DecideAsync` once before the heuristic return. The heuristic-only row stays green. | `Ranked_template_skips_decision_calls_without_a_decision_model_scorer`, false row. `Count.ShouldBe(0)` but was 1. |
| PC-3 | Break G-3. When every entry is `Heuristic`, call `DecideAsync` once. The empty row stays green. | Same method, true row. `Count.ShouldBe(0)` but was 1. |
| PC-4 | Break G-4. In the `units.ranked` branch, call `DecideAsync` when `candidate` is null and `check` is not null. | `Ranked_template_check_id_skips_the_decision_chain`. `Count.ShouldBe(0)` but was greater than 0. |
| PC-5 | Break G-5. At the end of `CheckEvidenceAsync`, when verify `Scorers` contain a `DecisionModel`, call `DecideAsync` on `context-relevance` with one noul question. `ComposePackAsync` reaches this only with a non-null scope. | `Ranked_pack_evidence_stays_on_the_template_heuristic`. `Count.ShouldBe(0)` but was 1. |
| PC-6 | Break G-6. Rethrow a refused answer instead of returning the heuristic. The timeout world is not what fails. | `Ranked_template_uses_heuristic_after_abandoned_decision_scorer`. The refusal world throws, or `Scorer` is not `template-heuristic`. |
| PC-7 | Break G-7. Let `DecisionChainException` from the timeout escape `RankAsync`. | Same method. The timeout world throws, or `Fallback` does not contain `timeout`. |
| PC-8 | Break G-8. Delete the `when` filter at line 530 so every `OperationCanceledException` becomes the deadline `TimeoutException`. | `Ranked_template_honours_the_caller_cancellation_token`. The cancelled caller throws `TimeoutException`. |
| PC-9 | Break G-9. Pass the render token into `DecideAsync` instead of the section token. On the deadline path the render returns while the decision is still in flight. The render token's source is disposed when `TryBuildAsync` returns; the section token stays alive until the abandoned task completes. | `Ranked_template_disposes_the_section_token_after_the_decision`. After the render returns and before the model is released, the captured token's source is disposed. |
| PC-10 | Break G-10. Add the scorer `NodeUsage` twice on the verify node. | `Ranked_template_asks_configured_context_relevance_chain`. `InputTokens` is `500 + 200 * questionCount`, not `500 + 100 * questionCount`. |
| PC-11 | Break G-11. Drop `OrderByDescending` on `Anchor` in `RankAsync`. Equal scores 950 then sort `Caller.cs` before `Lease.cs`. A mutant that sorts a strictly higher model score ahead of the anchor stays green: V-1 gives every unit 950. | Same method. `Units[0].Anchor` is false. |
| PC-12 | Break G-12. Initialise `Verify.Mode` to `Units`. | `Context_selection_defaults_stay_diff_and_tree_sitter_off`. `Mode` is `Units`. |
| PC-13 | Break G-13. Initialise `TreeSitterEnabled` to true. | Same method. `TreeSitterEnabled` is true. |
| PC-14 | Break G-14. Initialise `Scorers` to one `DecisionModel` entry. | Same method. `Scorers` is not empty. |
| PC-15 | Break G-15. Skip `Dispose` on the success path after `RankAsync` returns. | `Ranked_template_disposes_the_section_token_after_the_decision`. The finished-decision phase reports 1 registration, not 0. |
| PC-16 | Break G-16. Do not `Dispose` the section source from the `ForgetAbandoned` continuation. | Same method. After the blocked model is released, the caller source still has a registration (`still registered after 30s`). |

| PC | Filter |
|---|---|
| PC-1, PC-10, PC-11 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_asks_configured_context_relevance_chain` |
| PC-2, PC-3 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_skips_decision_calls_without_a_decision_model_scorer` |
| PC-4 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_check_id_skips_the_decision_chain` |
| PC-5 | `/*/*/ReviewVerifyUnitsTests/Ranked_pack_evidence_stays_on_the_template_heuristic` |
| PC-6, PC-7 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_uses_heuristic_after_abandoned_decision_scorer` |
| PC-8 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_honours_the_caller_cancellation_token` |
| PC-9, PC-15, PC-16 | `/*/*/ReviewVerifyUnitsTests/Ranked_template_disposes_the_section_token_after_the_decision` |
| PC-12, PC-13, PC-14 | `/*/*/ReviewVerifyUnitsTests/Context_selection_defaults_stay_diff_and_tree_sitter_off` |

### Out of scope

- Flipping `Mode`, `TreeSitterEnabled`, or `Scorers` in configuration. V-7 pins the property defaults. No `appsettings` edit. No process restart.
- A Python `ast` splitter, and editing `TreeSitterReviewUnitSplitter`, `AntiphonComposition`, `ScoreAsync`, or `BuildAsync`'s verify loop.
- `files.changed()`. CARD-2226 owns that handler.
- The 10-second render deadline's conversion to `TimeoutException` while the caller token stays live. Firing it needs a real 10-second wait or a deadline seam D-4 rejected. V-6 pins the caller-cancel path and the decision token. File reads staying on `renderToken` are the same limit.
- D-7's case of a model score strictly above the anchor's score. V-1 scores every unit 950, so that sort stays green (PC-11).
- A separate render for the categorise, select, and packs usage folds. G-10's double-add is inside the verify fold. A mutant that drops the list only at categorise, select, or the packs `NodeResult` stays green.
- `Reviewer_packs_use_the_grouping_mode_and_isolate_ranked_evidence`. It does not configure a `DecisionModel` scorer. V-5 is the witness. The existing method stays on nightly and rc.
- An unequal-score anchor test, a third skip argument for `Heuristic` followed by `DecisionModel`, and any `[Category("Slow")]` or Integration host.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget. CARD-1782: none.

| Test | Classification | Why it is in this account |
|---|---|---|
| `Ranked_template_pins_the_finding_and_applies_unit_filters` | Unit | R-1. Unedited. In CP-1. |
| `Ranked_template_uses_language_units_and_discovers_related_files` | Unit | R-2. Unedited. Four rows in CP-1. |
| `Ranked_template_uses_text_splitters_and_declared_related_globs` | Unit | R-3. Unedited. Four rows in CP-1. |
| `Reviewer_packs_use_the_grouping_mode_and_isolate_ranked_evidence` | Unit | Two argument rows. Not edited. Not a checkpoint row. |

### Cost

- Ordinary V/R floor (Code) = **14 minutes** estimated. That is the single `EstimatedMinutes`. It is not a measured p95 of these methods.
- Derivation. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) (source `14f6931eb`, not this SHA) records granted `Antiphon.Tests` checkpoint builds, n=105: median 507 seconds, p90 784 seconds. The median stays about 500 seconds above load 15. The about-44-second sample below load 15 was incremental. This row's `bin-c2230-s2/` is a fresh output, so the cold figure applies. Rows of at most 20 tests: startup median 12 seconds, execution median 9 seconds. This row executes 21 results, in that band. Expected wall is 784 + 12 + 9 = 805 seconds, rounded up to 14 minutes. Two times 784 seconds is 26.2 minutes and is not `EstimatedMinutes`. The importer row timeout is `max(15, 3 * 14)` = 42 minutes. The derived total is `max(30, 2 * 14 + 10)` = 38 minutes. No `totalTimeoutOverrideReason`. Slot-wait p90 421 seconds stays outside the 14 (CARD-1531). The collection plan is CP-1's `report.json` and TRX, which separate build and test. CARD-1404 remains the measurement card. No new card.
- PC floor (Mutation) = 16 controls × 2 sides × 14 minutes = **448 minutes** estimated. Each side re-leases its own build. Code does not pay this floor.
- Total = 14 + 448 = **462 minutes** estimated.
- Method-scoped filters save the other 16 results' execution only. The census execution median for a row of at most 20 tests is 9 seconds, so 16/17 of that is about 8 seconds a side. Across 32 sides that is about 5 minutes. The build is not saved. Savings are that 5 minutes, against the 448-minute build floor.
- R10. Process starts per new or changed test, setup and code under test: 0. No git, dotnet, shell, or HTTP. The four language rows load tree-sitter in process, as they do today. The timeout world throws `DecisionProviderException` on entry. No sleep and no 10-second wait. Pass or fail does not depend on host speed. No seam or budget gap. Do not route back to Plan.
- One lease per build. A PC loop re-leases per side. Exit 4 is not retried unleased or with `--no-slot`.

### Checkpoints

Closed list. One row, one build. Fresh `bin-c2230-s2/`, forward slash, and the path does not contain `ref` or `runtimes`. Head mode. `--expected-source-sha` is the committed S2 SHA. The row takes its own build slot. Do not wrap the checkpoint tool in `build-slot`. Direct builds stay on native `bin/` and `obj/` and do not pass `OutputPath`.

The adopted row was 14 executions and 8 minutes. Confirmation kept those seven methods and added three executions the adopted filter does not reach: pack evidence (V-5), the caller token (V-6), and the defaults pin (V-7). The render-deadline repair adds the slow scorer and the unrelated slow read, one result each. The dispose repair adds one result. The late-cancel repair adds one result. `Min` 21 is the executed-result floor. The abandon, cancellation, defaults, slow-scorer, slow-read, dispose, and late-cancel methods are one result each. The skip method is two. Language and text are four each. No operand is a prefix of another. Every operand has its own trailing `*`.

CP-1 runs after S2, when V-1, V-3, and V-6 are green. V-2, V-4, V-5, V-7, R-1, R-2, and R-3 are green on this base as well. A zero-test TRX is not a red witness. The Slice 1 red command stays unlisted.

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2230-units-ranked-chain-plan.md --rows CP-1 --expected-source-sha <S2 sha>`

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2230-s2/` | units-ranked | `/*/*/ReviewVerifyUnitsTests/(Ranked_template_asks_configured_context_relevance_chain*)\|(Ranked_template_skips_decision_calls_without_a_decision_model_scorer*)\|(Ranked_template_uses_heuristic_after_abandoned_decision_scorer*)\|(Ranked_template_check_id_skips_the_decision_chain*)\|(Ranked_pack_evidence_stays_on_the_template_heuristic*)\|(Ranked_template_honours_the_caller_cancellation_token*)\|(Ranked_template_pins_the_finding_and_applies_unit_filters*)\|(Ranked_template_uses_language_units_and_discovers_related_files*)\|(Ranked_template_uses_text_splitters_and_declared_related_globs*)\|(Context_selection_defaults_stay_diff_and_tree_sitter_off*)\|(Ranked_template_slow_scorer_uses_the_heuristic_when_the_render_wait_ends*)\|(Ranked_template_unrelated_slow_read_keeps_the_render_deadline*)\|(Ranked_template_disposes_the_section_token_after_the_decision*)\|(Ranked_template_keeps_a_finished_decision_when_dispose_precedes_the_deadline_cancel*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, R-1, R-2, R-3, slow scorer, slow read, dispose, late cancel | 21 executed, 0 failed, 0 skipped | 21 | 14 |
