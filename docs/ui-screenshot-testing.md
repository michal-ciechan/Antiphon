# UI screenshot testing & the backend-contract fixture chain

Three layers keep the UI documented, visually regression-guarded, and honest about what the
backend actually returns. **A story may only mock data that a backend integration test has
snapshotted** — that's the whole trick.

```
ContractSnapshotTests (tests/Antiphon.E2E)          ← REAL app: shared WebApplicationFactory/Kestrel + Postgres container
        │  captures + drift-guards scrubbed JSON
        ▼
client/src/test/fixtures/contract/*.json            ← the ONLY allowed source for story mock data
        │  imported + seeded into a QueryClient (no MSW — repo convention)
        ▼
*.stories.tsx (Storybook, port 17209)               ← component/page states, no volatile chrome
        │  rendered headlessly via the story iframe
        ▼
docs/ui-screenshots/*.png (+ README index)          ← visual docs + drastic-breakage tripwire
```

## Quick start: Storybook, a CDP browser and screenshots (any machine)

All commands run in `client/`. Run `npm ci` first if `client/node_modules` is missing.

1. **Storybook.** `npm run storybook` serves on http://localhost:17209 and stays up; stop it with Ctrl+C. The desktop AppHost runs
   it already as a managed npm app, so check the port first: `curl -sf http://localhost:17209/index.json` answers when one is up.
   That index lists every story id, which is the `id=` of the story's bare page
   `http://localhost:17209/iframe.html?id=<story-id>&viewMode=story`.
2. **A browser that speaks CDP on 9222.**
   - **Windows desktop:** the shared Edge already listens on 9222 ([external-site-operations.md](external-site-operations.md)).
     Use it, and start nothing.
   - **macOS, Linux or a headless host:** install playwright-core's Chromium once with `npx playwright-core install chromium`.
     It goes to the user's Playwright cache (`~/Library/Caches/ms-playwright` on macOS, `~/.cache/ms-playwright` on Linux), not
     the repo. Then run `npm run cdp-browser`, which is headless and uses a throwaway profile; add `-- --headed` for a window, or
     set `CDP_PORT` for another port. It prints `CDP ready: Chrome/<version> at http://localhost:9222` and runs until Ctrl+C. If
     the port already answers CDP, it starts nothing and leaves that browser to be used.
   - **Check it:** `curl -s http://localhost:9222/json/version` returns the browser and protocol version. Any CDP client works
     against it: playwright-core's `chromium.connectOverCDP('http://localhost:9222')`, browser-harness, or the DevTools `/json`
     endpoints.
3. **Screenshots.**
   - **The story set:** `npm run screenshots -- <story-id substring>` (section 3). It writes to `docs/ui-screenshots/` by default;
     set `SCREENSHOTS_OUT=<folder>` to look without touching the committed images, for example
     `SCREENSHOTS_OUT=/tmp/shots npm run screenshots -- pages-after-merge`.
   - **Any page:** `npm run cdp-screenshot -- <url> <out.png> [--width 1440] [--height 900] [--full] [--wait <selector>]`. It opens
     its own tab in the CDP browser, waits for the network to go quiet, saves the PNG and closes the tab. The browser stays up. For
     example, `npm run cdp-screenshot -- 'http://localhost:17209/iframe.html?id=pages-after-merge--environments&viewMode=story' /tmp/env.png`.
     It also works on the running app (http://localhost:17203).
   - **Another browser:** `BU_CDP_URL` points both screenshot scripts at a different CDP endpoint.

Never point these at a person's own browser profile. `cdp-browser` always uses a fresh temporary profile. Real external sites
(sign-ins, vaults) follow [external-site-operations.md](external-site-operations.md) instead.

## 1. Contract snapshots (`ContractSnapshotTests`)

- Uses **`SharedApp`** — one `AntiphonAppFixture` (Kestrel + Postgres testcontainer) per test
  session, because factory boot is the expensive part. New E2E tests that just need "a running
  app" should take `await SharedApp.GetAsync()` instead of constructing their own fixture
  (tolerate shared DB state: unique names/ids per test). Tests needing special flags
  (prebuilt frontend, mock executor) still construct their own.
- Each test drives a **deterministic scenario** through the real API (plus DB seeding for things
  only live sessions produce, e.g. transcript entries), then snapshots responses into
  `client/src/test/fixtures/contract/`.
- Scrubbing keeps snapshots stable: GUIDs → sequential placeholders, timestamps → a fixed
  instant, temp workspace paths → `<workspace>`. Content hashes/sizes stay real because the
  scenario content is fixed.
- **First run captures; later runs compare.** A drifted backend response fails the test. If the
  change is intentional: check every story consuming the fixture against the new shape, delete
  the fixture file, re-run to re-capture, commit both.

## 2. Stories seeded from fixtures

- Repo convention (see `DirectoryAutocomplete.stories.tsx`, `FilesReviewPanel.stories.tsx`):
  no MSW in Storybook — each story wraps the component in a `QueryClientProvider` whose cache is
  **pre-seeded from the contract fixture imports**, with `retry: false`, `staleTime: Infinity`,
  `refetchInterval: false`. Rendering is deterministic and network-free.
- Component stories contain **no volatile chrome** (navbar, live status badges, clocks) — that's
  what makes the screenshots comparable run to run. Page-level stories should mask or omit those
  regions.
- Components can expose small storybook-only hooks (e.g. `FilesReviewPanel`'s
  `initialSelectedPath`) to reach interesting states without play functions.

## 3. Screenshots (`npm run screenshots`)

- `client/scripts/storybook-screenshots.mjs` connects **over CDP to an already-running browser**
  (`BU_CDP_URL`, default `localhost:9222`: the desktop's shared Edge that browser-harness drives, or
  `npm run cdp-browser` elsewhere, see the quick start), renders every story's bare `iframe.html` (manager chrome never appears), disables
  animations/caret, waits for Monaco where present, and writes
  `docs/ui-screenshots/<story-id>.png` plus a `README.md` index.
- Uses the running Storybook on 17209 or boots one itself (`--ci`) and kills it after.
- Filter by story id substring: `npm run screenshots -- filesreviewpanel`.
- **Workflow**: after UI changes, regenerate and review the image diff in git — a drastically
  broken render is visible before anyone opens the app, and the committed PNGs double as UI
  documentation.

## 4. Per-PR screens (`client/scripts/screens-capture.mjs`, GitHub #238)

The committed PNGs above document the whole UI. For a single pull request, Antiphon's screens run
(`.antiphon/screens.yaml`; docs/features/017-team-home/design.md "Phase 4 as built") captures only
the stories the PR affects, at the base and the head, and shows them on the change page's Screens tab:

- `screens-lib.mjs` (pure, covered by `screens-lib.test.ts`) picks the affected story files: those
  the PR changed and those whose relative imports reach a changed file. A change under `.storybook/`
  or to a file the preview imports affects every story.
- `screens-capture.mjs` checks both commits out as detached worktrees, builds Storybook for just
  those story files (`STORYBOOK_STORIES`, read by `.storybook/main.ts`), screenshots each story at
  every viewport (desktop 1440x900 and phone 390x844 by default), diffs the pairs on a canvas, and
  flags overlapping or clipped controls the head introduced. A story that throws is recorded as a
  `render-error` finding (introduced when the base rendered it) instead of being measured.
- It launches its own headless Edge or Chrome through playwright-core (never the shared 9222
  browser); `SCREENS_BROWSER` (an executable) or `SCREENS_CDP_URL` overrides that.
- Run it by hand with a spec file: `node scripts/screens-capture.mjs spec.json`, where the spec has
  `repositoryPath`, `baseSha`, `headSha`, `changedFiles`, `viewports` and `outputDirectory`. The
  output folder gets `manifest.json`, `shots/` and the head build in `storybook-head/`.

## 5. The scenario book (`client/src/scenarios/`, GitHub #240)

One story per step of each team job (J1 to J9), titled `Scenarios/<job>/<n> <step>`, each with
`parameters.scenario` (job, step, person, goal) and the person set as the viewer (`scenario.tsx`).
docs/features/017-team-home/design.md "Scenario book as built" has the full list.

- `npm run screenshots` captures these at phone width too (`<id>--phone.png`).
- With `book: true` in `.antiphon/screens.yaml`, Antiphon makes the book at the default branch head
  (`screens-capture.mjs` with `mode: "book"`). It scores each step 1 to 5 for simple and obvious,
  from the screenshot, and shows the book on `/scenarios`. A person can override a score there, and
  the override is kept.
- The layout checks also catch text overlapping text, text squeezed to one word per line, content
  under a sticky bar, and a page wider than the screen (`textFindings` / `collectTexts` in
  `screens-lib.mjs`).
- On a PR, a scenario step whose score fell gets a flagged `score-drop` finding.
- To add a step, add a story to the job's file with `...step(job, n, title, PEOPLE.x, goal)` and a
  `render` seeded like the page stories (contract fixtures, or the shared `*Seed.ts` modules).

## Adding coverage for a new component

1. Add/extend a scenario in `ContractSnapshotTests` for the endpoints it consumes; run to capture
   fixtures.
2. Write stories that seed a QueryClient from those fixture imports (never hand-written shapes).
3. `npm run screenshots -- <story-id>` and commit the PNGs.
