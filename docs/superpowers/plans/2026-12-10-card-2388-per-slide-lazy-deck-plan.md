# CARD-2388 Per-slide lazy deck generation

Base `90cc09eb9e9aafab4589996e617bd0e1657ec76b` on `feat/card-task-89c607f1`. `origin/master` at plan time is `b6b5fa925ef0530f19c9acda07f329fb8cd71f1c`. The deck files named below are identical on the two tips (`git diff --stat` empty). `d25f0852e8a6d4999573d587a40c754d50a8a949` is an ancestor of that master. Per-slide generation is absent on both: `OpenAsync` takes no slide (`ReviewDeckService.cs` line 181 on `origin/master`), `POST /api/review-runs/{id}/decks/open` takes only `kind`, and there is no `prefetchNext` / `PrefetchNext` on the deck client or server.

CARD-2388 (GitHub #218) was closed by bulk triage and reopened because the acceptance says opening slide 3 generates slide 3 only, while `C218_Lazy_deck_generates_on_first_open_once_serves_the_cache_regenerates_one_slide_and_goes_stale_on_a_new_head` asserts the first open makes one call that returns every slide.

Already present, and left as they are: a lazy publish makes zero deck model calls; a stale head stays readable and is labelled with its SHA; regenerate-one-slide; `deck.generation` `lazy` / `auto` / `never`.

This is not a structural change. The work stays in the existing review-deck application service and the existing deck client. No new project, no new dependency, no migration.

Runner-defaults revision 2 was read, and the session-runner list was read (three runners). The checkpoints are the existing Integration fixture and Vitest. Omit `--runner` and `--platform`.

## Decisions

D-1. A lazy open that names a slide generates that slide only. `POST /api/review-runs/{id}/decks/open?slide=N` (1-based, the same index as `#/N` and as regenerate) stores the kind's fixed outline with no whole-deck call, fills slide N, and leaves every other model slide pending. The outline is `ReviewDeckKinds.Outline` for that kind, so the reviewer indices are stable: 1 The change, 2 Call path, 3 Read first, 4 Questions, 5 Rollout, 6 Test plan (`ReviewDeckKinds.cs` lines 28-29). Reviewer slide 3 is Read first, which code already writes (`SectionOf` returns null for that kicker, `ReviewDeckBuilder.cs` lines 166-177). Opening it makes no model call. The model-call witness is slide 2, Call path, one `SlideRequestMarker` call.

Rejected: keep today's variable assembly as the lazy slide list. `Slides` adds Call path once per flow and omits Read first and Questions when they are empty (`ReviewDeckBuilder.cs` lines 669-697), so "slide 3" is not knowable until the whole model answer exists.

Rejected: one cheap outline model call. The card allows code alone, and the kind outline plus `Prepare` already name the slides, the focus file, the hunks and the seeded findings.

D-2. `POST /decks/open` with no `slide` keeps today's whole-deck path, including the incremental update. `DeckKinds` and `DeckIncremental` call that form and expect one whole-deck or incremental call. The product client always sends `slide`.

Rejected: treat a missing slide as slide 1. That rewrites the incremental and per-kind open tests, which are not the missing behavior.

D-3. The server never generates a slide it was not asked for. `deck.prefetchNext` is a policy bool on `ReviewDeckPolicySettings`, null meaning false, on the winning `Deck` object the same way `Incremental` is (`ReviewPolicySettings.cs` line 425 replaces the whole object; line 622 is the incremental bool). The deck list returns the resolved value. The client requests slide N+1 only when that value is true and a next slide exists. Default off means one request.

Rejected: the server generates N and N+1 inside one open. The acceptance count would then depend on a side effect.

Rejected: a viewer preference. Preferences only lower `deck.generation`. This switch is policy, like `deck.incremental`.

D-4. Eager paths stay one whole-deck call: `deck.generation: auto`, the workflow deck node, `POST /decks` (Generate again, Update deck, Rebuild), and `POST /decks/multi`. Slide-scoped open does not call `UpdateAsync`. After a push, the old deck stays GET-able and labelled with its SHA. A later `open?slide=N` writes a new outline at the new head and fills slide N from scratch. It does not incrementally rewrite every slide.

Rejected: per-slide incremental update. The updater's job is to modify every slide (`ReviewDeckIncremental.cs`). That is the behavior this card stops on the open path.

D-5. A pending model slide is a real schema-valid slide: `pending: true` on `DeckSlide`, plus one card block whose body is `Not generated yet` with label `missing`. The published story schema does not set `additionalProperties: false`, and `ReviewDeckSchema.Validate` does not reject unknown fields. Do not bump `ReviewDeckSchema.Version`. A bump would change `PromptVersion` and mark every stored deck stale. `pending` is omitted when false.

Code-owned blocks are filled at outline time, with `pending` false: Read first (or a missing card when there is no focus file), Test plan, and the post-release tests slide. The change slide is pending and already carries the code files column, so the file list renders before the summary call. Generating The change replaces that slide with the assembled summary slide, which already includes the files column.

D-6. Cache stays one deck row keyed by repo, PR, head SHA, kind and prompt version. A slide is cached when that row exists and the slide is not pending. The second open of that slide, including a second viewer, makes no model call. The process gate stays the existing per-key semaphore (`ReviewDeckService.cs` lines 188-200), so two slide writes cannot interleave the story. Two different slides of one deck serialize. A deck stored before this change has no `pending` property, so every slide counts as done and a slide-scoped open is a cache hit.

D-7. Cost uses the columns that already exist. `Summary` sets `TotalCostUsd` to `CostUsd + RegenerationCostUsd` (`ReviewDeckService.cs` line 675). A first generation of a model slide adds that call to `CostUsd`, `InputTokens` and `OutputTokens`, and records a `ReviewDeckSlideVersion` with source `deck` and the call's tokens and USD. Regenerate stays source `regenerate` and still adds to `RegenerationCostUsd`. A code slide adds nothing. The slide toolbar shows the version on screen for source `deck` as well as `regenerate` (`DeckView.tsx` lines 76-79 today show only `regenerate`). The deck line stays the total so far. The cached badge stays the open response's `cached` flag.

Rejected: a new cost column or a schema version for per-slide usage. The version array and the two cost columns already hold it.

D-8. An out-of-range or non-integer `slide` is 400. `never` still refuses open, generate and download with 409. Download renders the stored story, including placeholders, and does not generate.

## Ground truth

| What the card assumes | What the code does |
|---|---|
| Opening slide 3 generates slide 3 only. | `OpenAsync` (`ReviewDeckService.cs` lines 176-201) calls `GenerateForAsync`, which calls `GenerateAsync` (`ReviewDeckSteps.cs` lines 85-127). That is one completion with `RequestMarker` (`ReviewDeckBuilder.cs` line 52) and `AssembleAsync` builds every slide. The route takes `kind` only (`ReviewRunEndpoints.cs` lines 467-470). |
| The outline exists before any slide call. | `ReviewDeckKinds.Outline` is a static label list returned on the deck list. Nothing stores an outline deck. The story exists only after the whole-deck call. |
| Prefetch of the next slide is a setting, off by default. | No `prefetchNext` field on `ReviewDeckPolicySettings`, `ReviewDeckListDto`, or `deckApi.ts`. |
| Nobody opening the deck means zero model calls and zero cost. | Lazy publish returns before `GenerateAsync` when the mode is not auto (`ReviewDeckSteps.cs` lines 58-62). `C218_Lazy_...` asserts `DeckCalls()` is unchanged after `WalkPublishAsync`. |
| A new head leaves the stored slides readable, labelled with their SHA. | `ListAsync` sets `stale` when the head or prompt misses (`ReviewDeckService.cs` lines 118-119). `GET /decks/{id}` does not generate. `staleReason` contains the short SHA. The next no-slide open generates a new deck (incremental when a previous deck exists). |
| Regenerating one slide is one call and leaves the others unchanged. | `RegenerateSlideAsync` (`ReviewDeckSteps.cs` lines 433-478) uses `SlideRequestMarker` and `AssembleSlideAsync`. A code-only slide throws and the route returns 409. |
| Each slide shows tokens and USD, and the deck total is the sum. | The toolbar badge renders only a `regenerate` version. The deck total is `CostUsd + RegenerationCostUsd`. `CostUsd` is the one whole-deck call. |
| `deck.generation` is lazy, auto, or never. | `ReviewDeckGenerationMode` and the viewer preference are already resolved in `SettingAsync`. |

## Slices

S1. Server, committed red then green. Replace the lazy method in `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckLazy.cs` with `C218_Lazy_opening_slide_3_fills_only_that_slide_and_a_model_slide_is_one_call`, and commit that red. On today's server, `open?slide=3` is ignored, one `RequestMarker` call fills every slide, and `prefetchNext` is absent, so the new assertions fail. Then make them pass.

The red method, still on the existing `ReviewEndToEndApiTests` factory, asserts:

- After `WalkPublishAsync` and before any open, `RequestMarker` and `SlideRequestMarker` counts are unchanged, and the list `state` is `none`.
- The list's `prefetchNext` is false.
- `POST .../decks/open?slide=3` returns `modelCalls` 0, does not increase either marker, and the stored reviewer story has kickers The change, Call path, Read first, Questions, Rollout, Test plan. Read first and Test plan are not pending. The change, Call path, Questions and Rollout are pending. The change slide's JSON contains the changed path `src/Lease.cs`. `ReviewDeckSchema.Validate` is empty.
- Reopening slide 3, and a second viewer opening slide 3, returns `cached: true` and `modelCalls` 0.
- `POST .../decks/open?slide=2` increases `SlideRequestMarker` by 1 and does not increase `RequestMarker`. The new request's `deck.slide` input contains `slide 2` and `Call path`. Call path is no longer pending. The change, Questions and Rollout still are.
- Regenerating slide 2 increases `SlideRequestMarker` by 1, leaves the other slides' JSON unchanged, and keeps both versions. The deck `totalCostUsd` equals `costUsd + regenerationCostUsd`.
- Regenerating slide 6 (Test plan) is 409, and the slide-call count does not move.
- Setting the iteration head to a new SHA makes the list `stale`, the old deck GET stays 200, and `staleReason` contains the old short SHA, with no new marker. `POST .../decks/open?slide=2` then makes one `SlideRequestMarker` call and no `RequestMarker` call. The old deck GET stays 200.
- With `Deck.PrefetchNext = true`, the list reports true, and one `open?slide=2` on a fresh run still makes exactly one slide call.

`C218_Deck_generation_auto_writes_at_publish_and_never_refuses_every_deck_route` is not edited.

Production edits for that green:

- `server/Api/Endpoints/ReviewRunEndpoints.cs`: optional `slide` query on the open route.
- `server/Application/Core/ByoaRouteScopes.cs`: the open-route note says a named slide generates that slide only, and no slide keeps one whole-deck call. The path and `reviews.write` scope stay.
- `server/Application/Review/Deck/ReviewDeckService.cs`: `OpenAsync` branches on the parsed slide. No slide calls the existing `GenerateForAsync`. A slide uses the new per-slide path. `ListAsync` sets `prefetchNext` from `Deck?.PrefetchNext ?? false`.
- `server/Application/Review/Deck/ReviewDeckBuilder.cs`: an outline builder from `Prepare`'s draft and the kind outline. Pending model slides use the card above. Code slides are filled from the draft. Reuse `SlideRequest`, `RejectSlideAnswer` and `AssembleSlideAsync` for the model slide. A model answer that assembles no slide becomes a missing card, the call's cost is still recorded, and the open does not fail.
- `server/Application/Review/Deck/ReviewDeckModel.cs`: `DeckSlide.Pending`, omitted from JSON when false.
- `server/Application/Review/Deck/ReviewDeckSteps.cs`: store the outline through the existing deck insert, then fill one slide. On a later slide, update the stored story. Record the first generation as a slide version with source `deck` and add the call into `CostUsd`, `InputTokens` and `OutputTokens`.
- `server/Application/Interfaces/IReviewDeckStore.cs` and `server/Infrastructure/Data/ReviewDeckStore.cs`: extend `UpdateSlidesAsync` so that update also persists generation cost, tokens and model. Existing arguments keep their meaning. `ReviewDeckStore.UpdateSlidesAsync` is the only writer. The test double in `tests/Antiphon.Tests/Review/ReviewDeckTests.cs` takes the new arguments.
- `server/Application/Settings/ReviewPolicySettings.cs`: `PrefetchNext` on `ReviewDeckPolicySettings`, null meaning false. No validator case: it is a bool, and a missing value is the default.
- `server/Domain/Entities/ReviewDeck.cs`: the `CostUsd` comment stops saying the cost is always one generation call.
- `docs/features/012-review-engine/api.md` and `docs/antiphon-api.md`: the open-route row gains optional `slide`, the one-slide behavior, and the unchanged no-slide behavior.

S2. Client. `client/src/features/review/deck/deckApi.ts`: `open` takes the 1-based slide and always sends it; `DeckList.prefetchNext`; `DeckSlide.pending`. `DeckTab.tsx` and `DeckStandalonePage.tsx` request the hash slide (`slideFromHash`, default 1, the same default as `DeckShell`) when the kind is `none` or `stale`. `DeckView.tsx` requests the displayed slide when it is pending, and requests the next slide only when `prefetchNext` is true. One in-flight set per slide index so the tab and the view do not loop. The slide-cost badge includes source `deck`. The standalone sentence stops saying one call writes every slide. The Rebuild tooltip stays: rebuild is still one whole-deck call.

`DeckTab.test.tsx`: the first open test expects a single `POST` whose query contains `slide=1` and no second slide. A hash of `#/3` sends `slide=3` and, with `prefetchNext` absent or false, does not send `slide=4`. With `prefetchNext: true` it sends `slide=4` once. The release-kind test's expected search becomes `?kind=release&slide=1`.

## Checkpoint shape

TestDesign turns this into the closed checkpoint list. Lane is Integration for the API witness and the client Vitest lane for the tab. One isolated build and one filter per dotnet row. The red row is red only while the production open path still ignores `slide`. A passing red row is a stub.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 red | `tests/Antiphon.Tests` | red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C218_Lazy_opening_slide_3_fills_only_that_slide_and_a_model_slide_is_one_call` | D-1, D-3, D-4, D-6, D-7 | 1 failed, 0 passed | 1 | 12 |
| CP-2 | S1 green | `tests/Antiphon.Tests` | green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/C218_Lazy_opening_slide_3_fills_only_that_slide_and_a_model_slide_is_one_call` | D-1, D-3, D-4, D-6, D-7, D-8 | 1 passed, 0 failed | 1 | 12 |
| CP-3 | S2 | client Vitest | client | `scripts/antiphon test-client DeckTab.test` | D-2, D-3, D-5, D-7 | the file passed, 0 failed | 1 | 2 |

CP-3 runs through `scripts/antiphon build-slot --label CP-3 -- scripts/antiphon test-client DeckTab.test`. Both dotnet rows run in this worktree with `--expected-source-sha` set to the commit they verify. No `--runner`, no `--platform`.

These stay out of the closed list. They pin the no-slide path, which S1 does not change:

- `C218_Deck_generation_auto_writes_at_publish_and_never_refuses_every_deck_route`
- `C219_Reviewer_release_and_summary_decks_of_one_pr_each_have_their_own_artifact_url_and_cache_and_the_comment_links_the_card`
- the open calls in `ReviewEndToEndApiTests.DeckIncremental.cs`

`tests/impacted-classes.json` has no glob for `server/Application/Review/Deck/**`, `ReviewRunEndpoints.cs`, `ReviewPolicySettings.cs`, `ByoaRouteScopes.cs`, or `client/src/features/review/deck/**`. No impacted-classes row.

## Performance budget

Selection is one Integration method on `ReviewEndToEndApiTests`, plus `DeckTab.test.tsx`. Category is the existing server Review integration batch for CP-1 and CP-2, and the client Vitest batch for CP-3. No new project reference and no new downstream production consumer. Wider suites stay on the rc lane.

The API method uses the class fixture `ReviewEndToEndApiTests.Factory` (`Shared = SharedType.PerClass`, `[NotInParallel("ReviewEndToEnd")]`), one schema clone and one `TestServer` for that class. The scripted completion host is in-process. There is no per-test container, migration, or seed. Data preparation is the existing scripted PR. Teardown is the fixture. The body makes a handful of HTTP calls and no model CLI, no reviewer process, and no Git subprocess.

This dispatch did not remeasure the method. The cited proxy is the 2026-11-30 developer-loop census (`docs/investigations/2026-11-30-dev-loop-speed.md`): Linux `Antiphon.Tests` builds under mixed load at median about 507 seconds, and small-row medians of about 12 seconds startup and about 9 seconds execution. CP-1 has no measured p95 of its own. EstimatedMinutes 12 is provisional and covers one analyzers-off compile plus the one method. The R5 budget for the row is 24 minutes, about twice that estimate. The checkpoint importer's `max(15, 3 * 12)` floor is the importer default, not this budget. Slot wait and `BUILD SLOT` time stay outside the 12 minutes. No test `[Timeout]` changes. A row that exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

CP-3 uses the client suite's existing `testTimeout` of 20 seconds. The file is jsdom and MSW. Provisional allowance 2 minutes, including the client compile. No new timeout.

Record the checkpoint TRX, phase lines and slot lines under the row's results root. External calls in CP-1 are the in-process HTTP calls and the fixture database. Record them as the fixture's existing phases. No new span.

## Existing tests affected

The open route gains an optional query. The path and scope do not change, so `ByoaScopeTests` still matches `POST /api/review-runs/{id}/decks/open`. `ReviewDeckListDto` gains `prefetchNext` with default false. `DeckSlide` gains `pending`, omitted when false. `UpdateSlidesAsync` gains arguments for generation cost, tokens and model; the persistence tests that call it with the current arguments keep compiling because the new arguments are optional and default to "leave the generation columns unchanged".

No migration. No operation-label change. No remote script. No statement-budget change.

## Risks

A lazy deck and an auto deck of the same kind can have different slide counts: lazy uses the fixed outline, auto uses `Slides` / `ReleaseSlides`. Regenerating a slide on an auto deck is unchanged, because that path looks up by the stored story.

A slide-scoped open after a push does not carry unchanged slides forward. The old deck remains readable. Update deck and Rebuild remain the whole-deck paths.

The deck-level semaphore serializes two different slides of one deck. That keeps the story write single-threaded. It does not add a model call.

## Out of scope

Making `auto`, the deck node, `POST /decks`, or `POST /decks/multi` per-slide. Per-slide incremental update. A viewer toggle for prefetch. A new story schema version. A new table of slide rows. Changing regenerate's 409 for a code-written slide.
