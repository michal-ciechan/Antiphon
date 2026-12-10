# CARD-2388 — first open writes the hash slide

Plan date: 2026-12-10. Card CARD-2388 (Antiphon board, GitHub #218). Stage: Plan, with verification folded in (the brief asked for a closed `### Checkpoints` table and `next: code`).

Ground truth was read on `origin/master` `c82fe0cce14c376462b9a5d736fc3d583588690c`, which contains the server land `20c53426f89a6abf1d9a1210e97b44be8e821503`. This plan branch `feat/card-task-6a24556d` is `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`, an ancestor of that master. `20c53426f` is not in this commit. Line numbers below are `origin/master` unless a file is unchanged on both (DeckShell, DeckStandalonePage).

No server file, route, DTO, or setting is in scope. Do not implement plan `c01013525541d73722584dd976b1d6cfc1aa0278` (only on `origin/feat/card-task-89c607f1`). That plan's `POST /decks/open?slide=N` and code-only outline are not what landed.

No input-waiting session is added. Nothing here changes what releases a session.

## Decisions

- **D-1. The first `openSlide` uses the hash index.** `DeckView` on master keeps `currentIndex` in `useState(0)` (`DeckView.tsx:50`) and its effect (`:53-58`) calls `slidesToOpen` for that 0. `CurrentSlide` (`:145-147`) reports the toolbar index only in a later effect. React runs that child effect first, but the parent effect in the same commit still closes over 0, so a deck opened at `#/3` posts slide 1 and then slide 3 whenever slide 1 is pending. `DeckShell` already shows the hash slide on the first render (`DeckShell.tsx:141`, toolbar at `:226`). `VersionedDeck` reads `location.hash` during render and opens `Math.max(0, deckSlideIndex(hash, count))`. Delete `CurrentSlide` and the `currentIndex` state. The URL stays the only index. Keep the `requested` ref so a second run of the same effect does not post twice.
  Rejected: waiting until `CurrentSlide` has reported (that is the bug); calling `setState` on the parent while `DeckShell` renders; teaching `slidesToOpen` to skip index 0 (a deck with no hash shows slide 1 and must still write it); the superseded `?slide=N` open.
- **D-2. One index formula.** Add `deckSlideIndex(hash, count)` next to `slideFromHash` in `deckApi.ts`, equal to the expression now inlined at `DeckShell.tsx:141`: `Math.min(count - 1, (slideFromHash(hash) ?? 1) - 1)`. `DeckShell` calls it. The open index clamps with `Math.max(0, …)`, which is the index the toolbar already passes.
  Rejected: copying the expression into `DeckView` only.
- **D-3. Prefetch stays off unless the list says on.** Leave `useDeckList(runId).data?.prefetchNext === true` (`DeckView.tsx:47`) and `slidesToOpen` (`deckApi.ts:409-414`) unchanged. Omitted and `false` both mean off, matching `PrefetchNext` null-as-false (`ReviewPolicySettings.cs:647-652`) and the list default `false` (`ReviewDeckService.cs:58`, flag at `:149`).
  Rejected: defaulting prefetch on when the list has not loaded, or when the field is absent.
- **D-4. The standalone sentence follows `perSlide`.** `DeckStandalonePage.tsx:53` says one model call writes every slide. With `deck.perSlide` on (null reads as true, `ReviewPolicySettings.cs:638-645`; `OpenAsync` writes the outline only, `ReviewDeckService.cs:210-212`), that sentence is wrong. When `list.data?.perSlide === false`, keep the current sentence. Otherwise say the open is the cached deck or one outline, and that each slide is written when opened. Update the comment at `DeckStandalonePage.tsx:12-13` the same way. The list is already loaded on that screen (`list.isLoading` returned earlier).
  Rejected: always replacing the sentence (false when `perSlide` is false). Prefetch does not belong in this sentence; this screen is the outline open.
- **D-5. The server land stays.** No edit under `server/`, no new route, no change to `deck.perSlide`, `deck.prefetchNext`, `deck.chain`, or `deck.timeoutSeconds`.
- **D-6. The witness renders `DeckView` at `#/3`.** One new Vitest file. The failing assertion, named exactly, is `expect(opened).toEqual([3])`. On current master the received value is `[1, 3]`. A second pure-function case would not go red: `deckSlideOpen.test.ts` already passes the index in.
- **D-7. The first-write badge is a follow-up, not this change.** The toolbar badge renders only when `source === 'regenerate'` (`DeckView.tsx:99-103`). `UpdateOpenedSlideAsync` adds the open onto the deck cost columns and writes no slide version (`ReviewDeckStore.cs:159-163`). A slide's first write still has no tokens/USD badge. Do not build that here.
- **D-8. Code starts from a tree that contains `20c53426f`.** This plan commit does not merge or rebase `origin/master` (the task ref is fast-forward-only; landing rebases). The `DeckView` in this branch has no `currentIndex` and no `openSlide`. Editing that file does not fix the gap.

## Ground truth

| What the card needs | What `origin/master` does |
|---|---|
| Opening slide 3 writes slide 3 only | Server: `OpenSlideAsync` writes the slide it is given (`ReviewDeckService.cs:347`, route `POST .../decks/{deckId}/slides/{slide}/open` at `ReviewRunEndpoints.cs:487`). Client: the first effect writes pending index 0 (`DeckView.tsx:50-58`) before the hash index arrives (`:145-147`). `#/3` is index 2 (`slideFromHash` at `deckApi.ts:471-474`; `DeckShell.tsx:141`). |
| Prefetch of the next slide is off by default | Server list `prefetchNext` defaults false and is true only when the setting is true (`ReviewDeckService.cs:58,149`). Client posts the next pending slide only when `prefetchNext` is true (`deckApi.ts:413`). |
| `POST .../decks/open` writes every slide | With `perSlide` on, that post writes the outline only (`ReviewDeckService.cs:210-212`). `perSlide: false` still writes the whole deck (`ReviewPolicySettings.cs:641`). The standalone sentence still claims every slide (`DeckStandalonePage.tsx:53`). |
| Each slide shows tokens and USD | Deck total includes the open (`ReviewDeckStore.cs:159-161`). The per-slide badge does not (D-7). Out of scope. |
| This branch already contains the landed client | It does not. `20c53426f` is on `origin/master` only. |

`slidesToOpen` is 1-based: pending index 2 with prefetch off returns `[3]` (`deckApi.ts:412`). The pure tests in `deckSlideOpen.test.ts` (added by `20c53426f`) already pin that. They do not render `DeckView`.

Existing tests affected: the new render witness, one new assertion in `DeckStandalonePage.test.tsx`, and regression of `deckSlideOpen.test.ts`, `DeckShell.test.tsx`, and `DeckTab.test.tsx` (a deck with no `pending` must still post no slide open). No migration, public server DTO, route, operation label, or remote-script change. Impacted-classes (CARD-1782): none. No `tests/impacted-classes.json` glob matches `client/src/features/review/deck`.

Not structural. The client calls the route `20c53426f` already published. No new project and no layer crossing.

## Slices

### S1 — red witness, committed before the fix

- `client/src/features/review/deck/DeckView.open.test.tsx` (new). Render `DeckView` through `renderWithProviders` after `window.history.replaceState` to `/reviews/<runId>/decks/<deckId>#/3`, same hash setup as `DeckShell.test.tsx`. Mock `@xyflow/react` the way `DeckTab.test.tsx` does (`ReactFlow: () => null`), or the import fails and the red is not the assertion.
  - MSW: `GET /api/review-runs/:id/decks` returns a list whose body omits `prefetchNext`. `GET /api/review-runs/:id/decks/:deckId` returns four slides and `story.pending` of `[0, 2, 3]` (0-based). `POST /api/review-runs/:id/decks/:deckId/slides/:slide/open` appends `Number(params.slide)` to `opened` and returns `{ deck, slide, cached: true, modelCalls: 0 }` so `useOpenSlide` does not replace the cached story.
  - After `settleQueries`, the only assertion that decides the witness is `expect(opened).toEqual([3])`. Test name: `a deck opened at hash slide 3 writes that slide only`. Four slides are required so `#/3` is not clamped to the last slide.
- `client/src/features/review/deck/DeckStandalonePage.test.tsx`. Two tests on `/reviews/<runId>/decks/current`, asserted on the first paint of `deck-page-generating` (do not wait for the open mutation to navigate away):
  - `perSlide: true` (and a list that omits `perSlide`, same expectation): `expect(screen.getByTestId('deck-page-generating')).not.toHaveTextContent('writes every slide')` and `toHaveTextContent('one outline')`. The first of those fails on today's sentence.
  - `perSlide: false`: the node still has `one model call that writes every slide`. This passes before the fix.

### S2 — the fix

- `client/src/features/review/deck/deckApi.ts` — add `deckSlideIndex` beside `slideFromHash` (`deckApi.ts:470-474` on master). Do not change `slidesToOpen`.
- `client/src/features/review/deck/DeckShell.tsx:141` — call `deckSlideIndex(location.hash, count)`.
- `client/src/features/review/deck/DeckView.tsx:46-61` and `:75`, `:144-148` (master) — delete `currentIndex` and `CurrentSlide`. Open from `Math.max(0, deckSlideIndex(location.hash, slideCount))`. Leave `prefetchNext === true` and the `requested` ref.
- `client/src/features/review/deck/DeckStandalonePage.tsx:12-13` and `:53` — D-4 copy.

Touch no other production file.

## Verification design

- **V-1.** Rendering `DeckView` at `#/3` with pending indexes 0, 2, and 3, and with `prefetchNext` omitted, posts exactly `[3]`. Red assertion: `expect(opened).toEqual([3])`, received `[1, 3]`.
- **V-2.** On `/decks/current`, when `perSlide` is omitted or true, the generating text does not contain `writes every slide` and does contain `one outline`. Red assertion: `not.toHaveTextContent('writes every slide')`.
- **V-3.** When `perSlide` is false, that text still contains `one model call that writes every slide`.
- **R-1.** `slidesToOpen` stays as pinned by `deckSlideOpen.test.ts` (4 tests).
- **R-2.** `DeckShell` hash navigation stays (`DeckShell.test.tsx`, 4 tests).
- **R-3.** `DeckTab` still posts no slide-open for a story with no `pending` (`DeckTab.test.tsx`, 5 tests). The first test still expects a single `POST .../decks/open`.

### Checkpoints

Closed list. Run each row once through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2388-deck-hash-slide-plan.md --expected-source-sha <committed HEAD> --rows CP-n`, after that row's `After` slice is committed. CP-1 runs at the S1 commit only: exit 1 is the witness, and the row is not re-run at the S2 SHA (it would go green and would no longer match this Expect). A CP-2 failure is fixed and CP-2 is re-run. Review's green receipt is CP-2. No `--runner` and no `--platform`. Command rows run under `sh -lc`; the commands below contain no `#`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | n/a | c2388-open-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/deck src/features/review/deck/DeckView.open.test.tsx src/features/review/deck/DeckStandalonePage.test.tsx` | V-1, V-2, V-3 | exit 1; 6 tests; `expect(opened).toEqual([3])` received `[1, 3]`; `not.toHaveTextContent('writes every slide')` failed; V-3 and the three existing standalone tests passed | n/a | 6 | true |
| CP-2 | S2 | n/a | c2388-open-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/deck src/features/review/deck/DeckView.open.test.tsx src/features/review/deck/DeckStandalonePage.test.tsx src/features/review/deck/deckSlideOpen.test.ts src/features/review/deck/DeckShell.test.tsx src/features/review/deck/DeckTab.test.tsx` | V-1, V-2, V-3, R-1, R-2, R-3 | `CLIENT TESTS EXIT CODE: 0`; 19 passed, 0 failed | n/a | 8 | true |

Vitest paths are relative to `client/` (the runner's cwd). `--typecheck-project` is the app project only (`client/tsconfig.app.json` includes `src`, so the new test is in it; `tsconfig.node.json` is `vite.config.ts`). `--lint-path client/src/features/review/deck` lints that directory. Both flags are `--flag value`, not `--flag=value`.

### Cost

Ordinary floor is 6 + 8 = 14 minutes. No row, selection, or run is over 30 minutes. No Debug task.

## Performance budget

Selection is the two command rows above. No `Antiphon.Tests` project, no AppHost, container, database, migration, or model call. MSW answers every request.

This dispatch did not measure a p95. `client/node_modules` has no vitest here, and `logs/client-tests.log` is absent, so npm ci was not run just to time the gates. The 6 and 8 minute figures are provisional, taken from the nearest client checkpoint shape (CARD-1475 CP-4, 5 minutes for one file through `test-client`, including its gates) plus one extra minute on CP-1 for the second file and two on CP-2 for three more files in the same directory. The gates are narrowed (app typecheck, deck-directory lint) so the row is not a whole-client lint. If the first CP-1 wall exceeds 6 minutes, report the measured minutes in the Code report; do not raise the column to absorb a hang.

Phases, steady state: typecheck, then lint, then the Vitest body. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of EstimatedMinutes. No snapshot, seed, or teardown. `renderWithProviders` builds a new `QueryClient` per render; the MSW server is the suite's existing one.

The only test timeout is `testTimeout: 20_000` in `client/vite.config.ts`. A jsdom render of this deck is well under a second; 20 seconds is already more than twice that, and a per-file override is refused. The checkpoint tool's row deadline is `max(15, 3 * EstimatedMinutes)`: 18 minutes for CP-1 and 24 for CP-2. That is the tool floor, not a Vitest timeout. Slot wait is printed on the CHECKPOINT line and is not part of the 14 minute floor.

Recording: `logs/client-tests.log` (the `CLIENT TESTS EXIT CODE` line) and the row's `report.json`. No external-call span.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. The two controls edit the same file, so they run one at a time, restored between them. Each red and each green is:

`scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/deck src/features/review/deck/DeckView.open.test.tsx -t 'writes that slide only'`

A gate failure is not a positive-control red. The red is exit 1 on that one test. Restore the source before the green run. Do not batch them. Do not use `deckSlideOpen.test.ts` for either control: those tests pass the index and the flag in, so neither mutant fails them.

- **PC-1, initial index.** Replace the `deckSlideIndex(location.hash, count)` open index with `0`. Red: `expect(opened).toEqual([3])` received `[1, 3]`. Restore. Green: received `[3]`, exit 0.
- **PC-2, prefetch-off default.** Replace `data?.prefetchNext === true` with `data?.prefetchNext !== false`. The witness list omits `prefetchNext`, and pending index 3 is the next slide. Red: received `[3, 4]`. Restore. Green: received `[3]`, exit 0.

## Follow-up

A slide's first write still has no tokens/USD badge (D-7). Worth a later card. Not this one.
