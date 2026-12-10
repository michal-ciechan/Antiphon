# CARD-2386 — PR deck prompts, style layers, and deck-prompt evals

## Verdict

All three acceptance criteria are met on current `origin/master` `3357c3587458d72eb8de44f264189326dd35d6a5`. The card can close Done. GitHub #220 is still open, labelled `status:review`, with the same text as the card.

The brief named `8682a5129e4af9c3f72847bf07b6458f398c0d34`. That commit is an ancestor of the tip. No commit between them touches the deck paths. The behaviour landed in `dc3005f3603de900976fe1aa802a226e21243e26` (2026-12-09, `feat(review): deck prompts from the layer stack, with deck evals (#220)`), which is an ancestor of both SHAs. Line numbers below are that tip; the deck files are identical there and in this worktree (`e4edf886bd13b938f90e0f42d6ebaf0484605fed`).

No tests were run. The mechanism is the source and the tests committed in `dc3005f360`.

## Acceptance

### 1. A repo-layer `prompts/pr-deck/style.md` overrides the company file, and the deck records the layer — met

`ReviewDeckPrompts.Resolve` walks instance files, then the bundles, later winning (`server/Application/Review/Deck/ReviewDeckPrompts.cs:125-148`). A whole file replaces the layers below it (`:247-255`). `Repo_style_overrides_the_company_file_and_the_stamp_names_the_repo` asserts the repo line replaces the company line and the style part is `layerKind` repo, file `prompts/pr-deck/style.md` (`tests/Antiphon.Tests/Review/ReviewDeckPromptTests.cs:44-61`).

The same resolver covers the rest of the wanted layer list:

- Instance, then company, then repo (`ReviewDeckPromptTests.cs:64-95`). Instance files come from `Review:Layers:DeckPromptsPath` (`ReviewDeckPrompts.cs:159-161`, `server/Application/Settings/ReviewLayerSettings.cs:63-66`).
- A team `prompts/pr-deck/style.patch.md` appends onto the built-in rules and the stamp says patched and team (`ReviewDeckPromptTests.cs:98-113`). Patch targets accept `pr-deck/style` and `pr-deck/slide-<kind>` (`server/Application/Review/Layers/ReviewPromptPatches.cs:46-49` and `:849-850`).
- A repo `prompts/pr-deck/slide-release.md` changes only the release kind (`ReviewDeckPromptTests.cs:116-134`).
- `sources.lock` records a style patch against system and a whole style file against its parent (`ReviewDeckPromptTests.cs:137-158`, writer `server/Application/Review/Layers/ReviewLayerDrift.cs:483-502` and `:564-569`).

The deck stores the stamp on the story and shows it:

- Eager generation: `story with { Prompts = prompt.Stamp }` then `prompt.Record(walk)` (`server/Application/Review/Deck/ReviewDeckSteps.cs:198-200`). Same on the outline (`:91-92`), an incremental update (`:348-351`), a regenerated slide (`:573-575`), and a multi-PR deck (`server/Application/Review/Deck/ReviewDeckService.cs:651-657`).
- `Record` writes the run's config stamp when the run already has one and a layer file or a patch supplied the part (`ReviewDeckPrompts.cs:34-41`, `server/Application/Review/Execution/ReviewWalk.cs:505-514`). An unchanged built-in part stays `system` on the story stamp and is not written onto the run stamp (`ReviewDeckPrompts.cs:260-273`).
- The Deck tab prints the line (`client/src/features/review/deck/deckApi.ts:434-441`, `client/src/features/review/deck/DeckView.tsx:135-138`). The witness expects `style from company ...; slide from repo ..., patched` (`client/src/features/review/deck/deckPrompt.test.ts:11-22`).
- The single-file download renders the same line with no script (`server/Application/Review/Deck/ReviewDeckHtml.cs:38-51`, placeholder at `:101`).

### 2. An eval over two named deck-prompt variants and pinned PRs reports the metrics and cost — met

`ReviewDeckEvals.Load` reads review-eval YAML and refuses a case with no `baseSha` or `headSha` (`server/Application/Review/Deck/ReviewDeckEvals.cs:74-84`). `Load_requires_a_pinned_base_and_head` covers both (`tests/Antiphon.Tests/Review/ReviewDeckEvalTests.cs:33-60`).

`Measure` returns words per slide, verbatim identifier share, unresolved references and factual errors (`ReviewDeckEvals.cs:94-118`). `RunAsync` returns one `ReviewDeckEvalVariantReport` per named variant with those figures plus generation `CostUsd` (`:39-40`, `:163-174`). `A_pairwise_run_hides_variant_names_and_reports_the_win_rate_and_cost` asserts words 31, share 0.5, unresolved 4, factual errors 4, and cost 0.8 for the house variant (`ReviewDeckEvalTests.cs:74-107`). A variant is a name plus a layer stack (`ReviewDeckEvals.cs:15-17`).

`ReviewEvalService.StartAsync` does not call this type. The land commit says that on purpose: tests drive the library, and the caller supplies the generator and the judges. That is outside the acceptance text, which does not ask for a route.

### 3. The pairwise judge sees the decks in random order without variant names, and the report shows the win rate — met

`Swap` puts the first variant on the right when the low bit of `SHA256(seed + case name)` is set (`ReviewDeckEvals.cs:87-92`). The view is labelled only `Deck 1` and `Deck 2` (`:56-57`, `:150`). The test checks the JSON contains neither variant name and that each report's `Wins` and `WinRate` follow that swap (`ReviewDeckEvalTests.cs:86-106`). A model and a human who disagree tie (`ReviewDeckEvals.cs:151-159`, `ReviewDeckEvalTests.cs:116-124`). Pairwise uses the first two variants; the acceptance asks for two.

Judge-call cost stays on `ReviewDeckJudgeVote` and is not added into the variant `CostUsd`. The report's cost is generation cost, which is what the test locks (house 0.8, plain 0.2) while the fake judge returns 9.

## Overlap

No remaining slice. The named in-flight files (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`) do not reference `pr-deck`, `ReviewDeckPrompts` or `ReviewDeckEvals`. Later deck commits on this tip (`20c53426f8` #218, `d15cb34c1d` #219, `34d86324e4` CARD-2388) do not change these acceptance points.

## Remaining uncertainties

No database row was read. Whether a live deck's story JSON carries `prompts` is the write path above, not a stored deck.

## Not done, noted

The land commit left a deck-eval HTTP route unbuilt; the acceptance criteria do not require one.
