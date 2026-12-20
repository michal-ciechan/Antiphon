# CARD-2629 — Keyboard access to review runs and PR details

Use the existing run title link for the card's click area. Show the same PR details on keyboard focus and pointer hover. One client slice, with verification folded into this plan.

## Ground truth

Checked the three claims against fetched `origin/master` at `796a5729d063e9dbaea424b0a6108f9207b2e715`. The client sources match the assigned base `4844eb669d63798669bef896e6a4063b77a60452`. Paths in this table are relative to `client/src/`.

| Card assumption | What master does | Consequence |
|---|---|---|
| Keyboard users cannot open a run from the board. | Partly fixed by GitHub #286. In `features/review/runs/RunsBoard.tsx`, `BoardCard` already has an `Anchor component={Link}` title to `/reviews/${run.id}`. The surrounding `Paper` still has its own mouse-only `onClick` and pointer cursor. It also contains `RunPrRef` and the author's profile link via `AuthorLine`. | Tab and Enter on the title already work. The extra click handler can also catch clicks on PR panel text through React event bubbling. Remove the separate navigation path. |
| PR details only open on hover. | Confirmed. `shared/PrRef.tsx` wraps the reference and optional run icon in a span under `HoverCard.Target`. Mantine 8.3.17's standalone target handles mouse enter/leave and `HoverCard` owns its open state. The actual PR link has no focus or Escape handling or description. | Fix once in `PrRef`. Keep the checked host link and existing hover behavior. |
| Both text helpers copy unchecked URLs into prompts and notifications. | `shared/prLinks.ts` interpolates a supplied URL in both helpers. The production search in `client/src` found three `prMarkdown` calls in `features/byoa/pageContexts.ts` and no `prPlainText` caller or notification use. | Defer this optional formatting change. It would change copied output and has no bearing on keyboard access. |

## Decisions

- **D-1.** Keep one native React Router link with the visible title as its name. Make `Paper` a positioned, passive container. Stretch the title link's `::after` across it with absolute positioning and `inset: 0`, with a visible card outline on `:focus-visible`. Keep line clamping on inner title text so it cannot clip the hit area. Place the PR and author links and existing hover targets (round, gate, findings, health, models and cost) above that surface, leaving gaps clickable. Remove `useNavigate`, the paper click/cursor and the title's propagation workaround. Wrapping the paper in a link or button would nest controls. A second focus stop duplicates navigation. Native Enter and modified clicks suffice for a link. Space retains normal scrolling.
- **D-2.** Use one controlled Mantine `Popover` for the existing details markup, following `IgnoresChip` in `features/review/components/RunIgnore.tsx`. A second focus-only panel would duplicate content. Focus on the PR anchor opens immediately. Keep pointer delays (300 ms in, 100 ms out), including crossing into the portalled dropdown. Close when the PR link and panel have both lost focus and the pointer is outside. Escape dismisses even during overlap, cancels a queued open and leaves focus on the reference. Allow reopening on fresh focus or pointer entry. Clean up timers on unmount.
- **D-3.** Put `aria-expanded` on the actual details-bearing link. While open, connect `aria-controls` to the panel and `aria-describedby` to its summary using per-instance IDs (`useId`). Disable automatic target roles on the wrapper (`withRoles={false}`). The panel contains a host link, so avoid tooltip semantics and focus trapping. Keep `checkedPrUrl`, new-tab attributes, click isolation, optional run icon, text fallback and the no-details path intact.

## S1 — Board and reference accessibility

1. Commit and push the three witnesses below in new `client/src/features/review/runs/RunsBoard.test.tsx` and existing `client/src/shared/PrRef.test.tsx`. Run CP-1 against unchanged production code.
2. Apply D-1 in `client/src/features/review/runs/RunsBoard.tsx` and a small adjacent `RunsBoard.module.css`. Apply D-2 and D-3 in `client/src/shared/PrRef.tsx`. Commit and push, then run CP-2 on the same roster. No shared abstraction or dependency change.

## Blast radius and existing tests affected

`ReviewRunsPage` owns board selection. `RunPrRef` supplies details on the board, table, queue, run sections, header, workflow and person profile. Direct callers without details keep their current rendering. Keep the five existing `PrRef.test.tsx` cases for hover, checked URLs, text and row isolation. `OpenGateSurfaces.test.tsx` checks the board's gate label and `prRefScan.test.ts` guards reference formatting. Both contracts stay unchanged. The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) returned no classes for the five paths. No migration, public DTO or route, operation label, remote script function or statement budget changes.

## Performance budget

Follow the [performance standards](../../testing-and-build.md#performance-standards). One client/jsdom batch per commit, two files, eight cases. No .NET project or downstream build. The [CARD-2532 measurement](2026-12-19-card-2532-plan.md#checkpoint-manifest) on Linux at `d3063f899f40e0aa04449d48d590adebf15b2cf2` under load 40–44 covered two files and 15 cases. Cold execution took 402 s, warm 54 s including 20 s Vitest. Slot waits were 45 s and 135 s separately.

- **Provisional for CARD-2629.** One sample per cache state is insufficient for p95. Allow 8 min cold (CP-1) and 2 min warm (CP-2), 10 min total excluding admission. Budget up to 6 min cold for one dependency install plus typecheck/lint, 1 min warm for gates, and 1 min each run for Vitest startup, transforms, bodies and cleanup. Expect under 2 s per case including render, events and unmount. No per-case child processes on either OS. Shell, PowerShell, CLI, Node gates and Vitest workers are batch costs.
- Share the fixed-time seed once. Each render gets fresh providers, DOM and history cleanup. Existing MSW handles avatar reads. No real network in cases, containers, host, database, migrations or restores. Use observable DOM transitions and controlled timers for delay races, never sleeps.
- [CARD-2570](2026-12-18-card-2570-review-latest-gate-plan.md#performance-budget) measured 13 scoped client commands on Debian 12, load 4.47–61.81. Execution p95 was 214 s (`ade0867cf69637c125a6c8237f0fc0c7d5f2df1a`), admission p95 495 s. Round twice each proxy up to 8 min execution and 17 min for admission, 25 min wall per invocation. Keep Vitest's shared 20 s limit.
- Retain both ignored `.antiphon/checkpoints/<run-id>/` directories with SHA, platform, host/load, waits, install/gate phases, verbose per-test times and outcomes. Mark unknown spans separately. Refine provisional estimates from these rows and the next three comparable routine samples per OS. Escalate any selection or run over 30 min to Debug with timings.

## Verification design

Use `renderWithProviders` and `userEvent.setup()` from `client/src/test/utils.ts`. Keep the real router, Mantine and links. Use a single known run from `createSeed(now)` with a PR URL, author and title. Reset history after the board case.

| ID | Vitest witness | Observable result and pre-fix failure |
|---|---|---|
| V-1 | `RunsBoard.test.tsx` · `C2629_card_opens_once_and_PR_details_are_independent` | Hover the PR, click non-link author text inside `pr-ref-card` and assert the route stays put. Expect red from the click bubbling to `Paper`. Check independent PR, profile and single named run links with no interactive ancestor. Press Enter on the PR (prevent external default only) and check the route stays put. Tab to the title and press Enter. Verify one history entry at the run path. Repeat by clicking the run link from a fresh route. |
| V-2 | `PrRef.test.tsx` · `C2629_tab_describes_the_PR_and_blur_closes` | Tab to the reference without moving the pointer. Check the open state, resolved IDs and accessible description with title, author, state and both branches. Tab onward to the adjacent run icon. Verify dismissal, collapsed state and no stale references. Master never opens on focus. |
| V-3 | `PrRef.test.tsx` · `C2629_escape_dismisses_hover_and_focus_without_navigation` | Hover to show the panel, focus the PR and press Escape with the pointer still there. Verify dismissal past the hover delay, retained link focus and no parent click or navigation. Leave and refocus to reopen. Master leaves the hover panel open. |

**R-1.** The five existing PR cases pass in both rows. Keep the hover-only path and portal link checks. For visual inspection, first run `scripts/antiphon client-mode --status` and confirm the built bundle contains the fix. Check card padding and title clicks, visible keyboard focus, independent PR/profile clicks and badge hovers. jsdom cannot prove hit testing or focus-ring geometry. This inspection adds no browser build or E2E row.

**D-1 repair (Review 186cc576).** Replay CP-1 before the repair and CP-2 after it. All eight original cases should now pass in both rows. Run CP-3 on each commit with Playwright's Chromium headless shell installed. It builds the client once and checks the loaded client SHA. With one local running card, click the gap between badges, the space beside a wrapped badge and the plain findings count. Each click must follow the title link. Moving the pointer over the elapsed time must hover the timestamp with its Started title. All four should fail before the repair.

For CP-3 use a provisional one-minute execution budget and the same 17-minute admission allowance. Review measured 7 s for the bundle and 57 s across four browser inspections. Retain the two repair measurements and the next three comparable runs to refine the estimate.

### Positive controls pending

Only if separately commissioned for Mutation, run each named case alone, require the indicated assertion failure, restore and confirm green. No mutations in Code or Review.

| PC | Change | Expected red |
|---|---|---|
| PC-1 | Restore the paper's unconditional navigation handler. | V-1 changes route on panel text. |
| PC-2 | Remove focus opening while retaining hover. | V-2 finds no panel on Tab. |
| PC-3 | Disconnect the summary ID from the link. | V-2 loses the accessible description. |
| PC-4 | Ignore Escape while hovered. | V-3 still finds the panel. |

### Checkpoints

Closed list for the Any OS client lane. Use live runner defaults. Run each row separately, substituting its ID and full committed HEAD.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2629-runs-board-keyboard-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 8m --total-timeout 8m --hard-wall-timeout 25m --total-timeout-override-reason "CARD-2629 one client row at twice comparable p95"
```

On exit 75 use `scripts/antiphon checkpoints wait --run <run-dir>` until terminal. The row owns its slot. Exit 4 means unrun. PowerShell resolves `scripts/antiphon test-client` across command shells. Match both exact paths and the verbose roster. Keep each CHECKPOINT line, counts and client exit footer. CP-1 must record the expected assertion failures. A gate failure, missing test or setup error gives no red evidence.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | n/a | c2629-red | `pwsh -NoProfile -Command scripts/antiphon test-client src/features/review/runs/RunsBoard.test.tsx src/shared/PrRef.test.tsx --reporter=verbose` | V-1, V-2, V-3, R-1 | 8 executed, 3 named failures, 5 passed, 0 skipped, client exit 1 | n/a | 8 |
| CP-2 | S1-green | n/a | c2629-green | `pwsh -NoProfile -Command scripts/antiphon test-client src/features/review/runs/RunsBoard.test.tsx src/shared/PrRef.test.tsx --reporter=verbose` | V-1, V-2, V-3, R-1 | 8 passed, 0 failed or skipped, client exit 0 | n/a | 2 |
| CP-3 | D-1 | n/a | c2629-hit-testing | `npm --prefix client run build && node client/scripts/runs-board-hit-testing.mjs` | D-1, R-1 | 4 Chromium cases, 4 failures before repair, 4 passes after | n/a | 1 |
