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

Selection: one `Antiphon.Tests` row, the seven methods in the checkpoint table, category Unit. No downstream project. `ReviewVerifyUnitsTests` is the changed class; the row is the methods this slice adds or whose packed text `RankAsync` can change. The rest of that class goes through `BuildAsync` or the verifier and stays on nightly and rc.

No measured p95 for `ReviewVerifyUnitsTests` at `cd01c8c87261ffa585b17937a78a5d3a61777e8b`. `EstimatedMinutes` 8 is provisional for in-process fakes (CARD-1404). TestDesign replaces it from a measurement before Code. The row is not over 30 minutes, so no Debug task. No new `[Timeout]`. The checkpoint total stays the tool default `max(30, 2*sum+10)`, which is 30 for this one row. That default is not a measured 2x p95.

Phases: no container, database, migration, snapshot, or host startup. The test body is `VerifyWorld` (one `ServiceCollection` per test, the existing fixture, not shared). External calls are the scripted decision and completion models, in process, no HTTP. The four language argument rows of `Ranked_template_uses_language_units_and_discovers_related_files` load the tree-sitter parser, as they do today. Build time and build-slot wait are recorded apart from the test body. The row receipt is the checkpoint `report.json` and TRX under the row's results directory. Repeat-proof: none.

### Cost

Ordinary Code floor is 8 minutes, the `EstimatedMinutes` column. `--expect-about` for Code is that plus authoring. TestDesign may replace the 8 after it measures the row.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2230-s2/` | units-ranked | `/*/*/ReviewVerifyUnitsTests/(Ranked_template_asks_configured_context_relevance_chain*)\|(Ranked_template_skips_decision_calls_without_a_decision_model_scorer*)\|(Ranked_template_uses_heuristic_after_abandoned_decision_scorer*)\|(Ranked_template_check_id_skips_the_decision_chain*)\|(Ranked_template_pins_the_finding_and_applies_unit_filters*)\|(Ranked_template_uses_language_units_and_discovers_related_files*)\|(Ranked_template_uses_text_splitters_and_declared_related_globs*)` | V-1, V-2, V-3, V-4, R-1, R-2, R-3 | 14 executed, 0 failed, 0 skipped | 14 | 8 |

Min 14 is one execution of the chain method, two of the skip method, one of the abandon method, one of the check-id method, one of the pin method, four language rows, and four text-splitter rows. No operand is a prefix of another. The output directory does not contain `ref` or `runtimes`. Head mode, `--expected-source-sha` the committed S2 SHA. Native output. The row takes its own build slot.
