# CARD-2230 context selection against master

Date: 2026-12-10. Board card `a2e69ba1-1582-4b1d-8f8f-196c37810c20`, column InProgress, external GitHub [#107](https://github.com/michal-ciechan/Antiphon/issues/107) (open, labels `enhancement` and `status:review`, no comments). Compared with `origin/master` `3357c3587458d72eb8de44f264189326dd35d6a5`. The brief pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` is an ancestor of that tip. The context-selection sources cited below are unchanged between the task base `e4edf886bd13b938f90e0f42d6ebaf0484605fed` and that tip. `docs/features/012-review-engine/getting-started.md` gained four lines earlier in the file (CARD-2187), so its line numbers are the master file. No product build or test was run.

## Outcome

The structural-unit mechanism from #107 is on master. Verify does not use it until `Review:ContextSelection:Verify:Mode` is `Units` (the default is `Diff`). Python and C/C++ structural splits exist only when `Review:ContextSelection:Splitters:TreeSitterEnabled` is true, and Python is tree-sitter rather than an `ast` splitter. The template function `units.ranked` ranks with its own heuristic and does not run the configured scorer chain. The card is not fully met.

## Landed commits

All of these are ancestors of `3357c3587458d72eb8de44f264189326dd35d6a5`:

| Commit | Subject |
| --- | --- |
| `583ca31c34ee4da5aa88677603128b3b459d6dbd` | rank structural context for verify (#107) |
| `32df8c92b689bf388bdb9b1535f1b19438f6b9ff` | layering for the unit splitter (#106, #107) |
| `7f51e048dd2e93ac321c46e3ebe61a7eb06a742f` | verify relevance scoring and related paths (#107) |
| `1dbae9eded4fa88266327c2f5c0f5d5b15a43840` | YAML and JSON verify context (#107) |
| `2f39804d0e28cf8bdf3beb4b2b6006e7f1222765` | pinned structural context and related globs (#107) |
| `5464c059d0e65fd4a682a554568ebf78fd4ccf7a` | opt-in Tree-sitter context splitters (#107) |
| `44c441e61ab2df17da63cbf09a41ed63482f6dc1` | template context and per-check packs (#107) |
| `7d8bdb62a36e694028e0e8fe52b98ec123dff2e4` | pack-mode eval replay (#107) |

No checked-in configuration sets `Review:ContextSelection`.

## Acceptance points

| Point | Verdict | Evidence |
| --- | --- | --- |
| Unit shape `{id, kind, name, path, startLine, endLine, tokens}` | met | `ReviewSelectedUnit` at `server/Application/Review/ReviewVerifyUnits.cs:9-10`. `FileContext` prints id and tokens at `:50-51`. |
| C# Roslyn, in process: type header, `Type.Member`, field runs, enums | met | `server/Infrastructure/Review/ReviewCSharpUnitSplitter.cs:10-51`. A syntax error returns no spans (`:18-19`) and the paragraph fallback fills the file. Registered unconditionally at `server/Composition/AntiphonComposition.cs:309`. |
| Python (`ast`) | open | No Python `ast` splitter. `.py` / `.pyi` use tree-sitter grammar `Python` at `src/Antiphon.Review.Splitters.TreeSitter/TreeSitterReviewUnitSplitter.cs:75-77`, and only when `TreeSitterEnabled` is true (`AntiphonComposition.cs:311-312`). The flag defaults false (`ReviewContextSelectionSettings.cs:49`). Otherwise the file is paragraphs (`ReviewVerifyUnits.cs:321`, `:437-444`). |
| C/C++ (tree-sitter) | open as the running default | Same flag and type. Grammars at `TreeSitterReviewUnitSplitter.cs:78-80` (`.h` uses C++). Docs: `docs/features/012-review-engine/getting-started.md:3395-3398`. A parser error, a file over 1,000,000 characters, or a missing native library returns no spans (`TreeSitterReviewUnitSplitter.cs:20-40`). |
| YAML/JSON keys and list items, recurse into large keys, Kubernetes `Kind/name` | met | `server/Application/Review/ReviewStructuredUnitSpans.cs:39-74` and `:92-101`. Parse failure returns no spans (`:19-21`). Wired from `ReviewTextUnitSplitter.cs:14`. |
| SQL statements | met | `server/Application/Review/ReviewSqlUnitSpans.cs:85-96`. Unterminated quotes or comments return no spans (`:45`, `:56`). |
| Markdown headings | met | `ReviewTextUnitSplitter.cs:19-26`. |
| Anything else, and a splitter error, becomes paragraphs | met | `ReviewVerifyUnits.cs:320-342` turns gaps and an empty span list into `paragraph` units (`:437-444`). |
| Units over the cap are split into parts | met | `Parts` at `ReviewVerifyUnits.cs:345-361`. Cap is `MaxUnitTokens * 4` characters (`:109`), default 1,500 tokens (`ReviewContextSelectionSettings.cs:48`). |
| Pin the anchor unit | met | `ReviewVerifyUnits.cs:120-125` and `:391-395`. No matching unit leaves the finding for the diff fallback (`ReviewReviewSteps.cs:929-932`). There is no `PinAnchor` setting; pinning is always on. |
| Score the pool with a scorer chain (decision-model, then heuristic) | met on the verify path | `ReviewVerifyUnits.cs:127-171`. An empty scorer list becomes one heuristic scorer (`:127`). Decision-model failure continues to the next scorer (`:147-150`). Settings: `ReviewContextSelectionSettings.cs:22-44` (`Noul`/`Score`, level descriptions, `Mean`/`Mode`, chain `context-relevance`, 30,000 state tokens, 150,000 question characters). |
| Same chain for template `units.ranked` | open | `ReviewStateTemplate.cs:379-395` calls `ReviewVerifyUnits.RankAsync` and stores scorer `template-heuristic`. `ReviewVerifyUnits.Ranking.cs:27-65` scores with identifiers, triggers, changed lines and file class. It does not call `DecisionChain`. |
| Pack whole units to the budget; window an oversized anchor around the anchor line | met | Verify packer `ReviewVerifyUnits.cs:388-425`. Template packer `ReviewVerifyUnits.Ranking.cs:77-112`. Budget default 4,000 tokens (`ReviewContextSelectionSettings.cs:29`), applied as characters times 4 (`ReviewVerifyUnits.cs:158`). |
| Always keep the finding's hunk | met | Verify sends `hunk at the reviewed head` on the findings input (`ReviewReviewSteps.cs:969-971`). The template ranker prepends `Finding hunk:` (`ReviewVerifyUnits.Ranking.cs:78-79`). There is no `KeepHunk` setting. |
| Record chosen units, scores and scorer on the node execution | met | `ReviewFindingContext` at `ReviewVerifyUnits.cs:19-28`, stored on `VerifyOutput.ContextSelections` (`ReviewReviewSteps.cs:254`, `:933-934`, `:1119`). The node summary names the scorer and fallback (`ReviewReviewSteps.cs:936-939`, `:1459-1467`). Trace export reads `contextSelections` (`ReviewTraceExport.cs:731-745`). `DiffWindow.Describe()` (`ReviewDiffWindow.cs:45-58`) still describes the diff window; the unit record is the verify summary plus `ContextSelections`. |
| `Mode: units \| diff`, per-finding `BudgetTokens: 4000`, pool `changed-files` \| `changed+related` | met as settings; default remains diff | `ReviewContextSelectionSettings.cs:20-32`. Enum defaults are `Diff` and `ChangedFiles`. The verify gate is `ReviewReviewSteps.cs:910-923`. Docs state the default at `getting-started.md:3378-3379`. A shared budget split across findings is not implemented; each finding gets `BudgetTokens`. |
| Fallback to `ReviewDiffWindow` when there is no anchor or every scorer gives up | met | `ReviewReviewSteps.cs:929-932` and `:978`. Splitter failure stays on paragraph units rather than the diff, which matches the splitter table's paragraph fallback. There is no `Fallback` setting. |
| Packs stay on diff; per-check units are experimental | met | `ReviewPackContextMode` default `Diff` (`ReviewContextSelectionSettings.cs:12-17`). `UnitsPerCheck` splits groups at `ReviewSelectionSteps.cs:268-270` and skips the shared context plan at `ReviewContextPlanSteps.cs:43-45`. Docs: `getting-started.md:3418-3427`. |
| #101: configurable question, level descriptions, mean versus mode, System One or a chat dialect | met | Scorer fields `ReviewContextSelectionSettings.cs:34-44`, read at `ReviewVerifyUnits.cs:204-207` and `:299-317`. `DecisionChain.DecideAsync` (`server/Application/Review/Decisions/DecisionChain.cs:260`) selects the chain's model. System One is `JevSystemOneClient`; chat is `ChatDecisionModel` (`server/Infrastructure/Review/ChatDecisionModel.cs:8-12`), both registered at `AntiphonComposition.cs:1667-1670`. |
| #102: `file.units`, `file.unit`, `units.ranked`, `files.related` | met as template functions | Dispatch at `ReviewStateTemplate.cs:372-373`, `:483-515`. Docs: `getting-started.md:3462-3472`. `units.ranked` is the heuristic ranker above, not the verify scorer chain. |
| Per-language splitter map (`csharp: roslyn`, `python: ast`, …) | open as configuration | Splitter choice is by file extension in code, plus the one `TreeSitterEnabled` flag. The sketch's language keys are not settings. |

## In-flight overlap

Live board tasks at 2026-12-10T18:13Z (`GET /api/agent-tasks?boardId=8988ca03-7414-47ad-b0b6-51556c701703&status=Queued,Dispatched,Working,Blocked`) were seven Dispatched rows. The residual files are `ReviewContextSelectionSettings.cs`, `AntiphonComposition.cs`, `ReviewStateTemplate.cs`, `ReviewVerifyUnits.Ranking.cs`, `ReviewVerifyUnitsTests.cs`, and `getting-started.md`.

CARD-2226 (`467d88ba-638a-429e-89b3-b5205d7eb7c4`, Code, "add language to the changed files template line") is the collision: `files.changed()` is `ReviewStateTemplate.cs:235-236`, and the template ranker is the same file at `:379-395`. The other live titles (CARD-2411 symbol test files, CARD-2410 bot round limit, CARD-2412 summary-only replies, CARD-2280 regex-kind verification, CARD-2386 backlog compare) do not name these files.

The named hot files (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs` refresh/round/decide/sync, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`) are outside this residual.

## Remaining gap

Verify's default evidence is still the diff window. Structural Python and C/C++ units stay off, and Python is not an `ast` splitter. A pack or verify template that calls `units.ranked` does not ask the `context-relevance` chain.

Not done, noted: one plan should choose whether `Verify:Mode` becomes `Units` with the existing heuristic default, whether `TreeSitterEnabled` becomes true, and whether template `units.ranked` calls the verify scorer chain; the code slice is that choice only.

Recommended slice: that plan, then one small code change if a default or the template chain changes. Size is one settings default and/or the `units.ranked` branch plus `ReviewVerifyUnitsTests`, on the order of a short code task. Hold the `ReviewStateTemplate.cs` edit while CARD-2226 is in Code on that file.
