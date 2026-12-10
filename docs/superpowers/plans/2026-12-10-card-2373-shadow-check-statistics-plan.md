# CARD-2373 — per-check shadow statistics

Plan date: 2026-12-10. Card CARD-2373 (Antiphon board, GitHub #210, read-only public page). Stage: Plan. TestDesign is the next stage. This plan's `### Checkpoints` table is the closed row list TestDesign edits in place. Do not add a second `### Checkpoints` heading. Do not add `## Verification design` here.

Ground truth was read on `fbd349a91d048d8a02abf5b3d95f3f5115b8facb`, which is this branch tip and the brief's master. `7954bfb8268c9ffd1d85cce30c0d969c93296b62` is an ancestor. Requests 1 and 2 are met there. This plan is request 3's count half only.

`GET /api/runner-defaults` (revision 2, empty `kindDefaults`) and `GET /api/session-runners` were read. A Windows runner and Linux runners are dispatch-eligible. The card platform is Any. Checkpoints omit `--runner` and `--platform`.

No input-waiting session is added. Nothing here changes what releases a session (CARD-1083).

Not structural. `ReviewCheckDetails.History` stays the pure owner of the check's rates. The new numbers are a projection of JSON already stored on `ReviewNodeExecution.OutputJson`. No new project, seam, or layer crossing (`docs/architecture-principles.md`).

## Decisions

- **D-1. A shadow run is the stored `shadow` property, not a new column.** History treats a select candidate as shadow-JSON when that candidate object has a boolean JSON property `shadow`. Presence is read with `JsonElement.TryGetProperty("shadow")` before the value is bound to `bool`. `CheckSelection.Shadow` is not the discriminator: `ReviewWalk.Json` deserializes a missing bool as `false`, and `JsonIgnoreCondition.WhenWritingNull` (`ReviewWalk.cs:148-152`) still writes `false`. Post-`7954bfb` documents contain `"shadow"` and `"shadowSelected"`. The pre-`7954bfb` shape in `ReviewCheckStoreTests.Select` (`tests/Antiphon.Server.Persistence.Tests/Infrastructure/ReviewCheckStoreTests.cs:75-78`) has neither key. No migration: both facts already live in jsonb `OutputJson` (`SelectOutput` candidates, `CollateOutput.ShadowChecks`). No new table, column, or EF migration.
  Rejected: a `ShadowSelected` column on the run or the finding; treating a missing property as `false`.
- **D-2. Candidate rate and shadow-selected rate use the loaded shadow population.** `shadowRuns` = distinct runs whose latest select candidate for this check has a `shadow` property, inside the rows the page already loads. `shadowCandidateRuns` = those with `shadow: true` that reached the applies question. `candidateRate` = `shadowCandidateRuns / shadowRuns`. `shadowSelectedRuns` = those whose latest candidate has `shadowSelected: true` (and `shadow: true`). `shadowSelectedRate` = `shadowSelectedRuns / shadowCandidateRuns`. A `shadowSelected: true` row is a candidate even when `probability` is null (the refused-included and degraded-included paths). A row is not a candidate only when `shadow` is not `true`, or when `shadowSelected` is `false` and the reason is exactly `no trigger matched` or starts with `severity ` (the two early `Record` writes at `ReviewSelectionSteps.cs:136-144`). The later reasons (`"; applies p="`, `"; refused by every entry, included"`, `"; shadow selection unavailable"`, `"; selection unavailable, included"`) are candidates. Rates are null when their denominator is null or 0. A denominator above 0 with a zero numerator is `0.0`.
  Rejected: dividing by every run in the viewer's 90-day scope (a check absent from that run's catalogue is not stored, so the scan cannot tell "not a candidate" from "not in the set"); dividing candidate rate by `shadowCandidateRuns` (that rate is always 1); counting a trigger miss as a candidate (the select summary's "candidates" are the applies list, `ReviewSelectionSteps.cs:147-148` and `:227`).
- **D-3. Runs with no shadow JSON show none.** When no loaded select candidate has a `shadow` property and no collate outcome is counted, every new stats field is null. The page renders that as `No shadow record in the last {windowDays} days.` and does not render `0` or `0%`. A loaded mix of legacy and post-`7954bfb` rows omits the legacy rows from both numerators and denominators and shows real numbers, including `0.0`, for the rest. `ShadowRuns` is null or at least 1. It is not used as a zero stand-in.
  Rejected: showing `0%` for a window whose stored documents predate `7954bfb`.
- **D-4. Pass, finding, and unverified are one status per run, from collate `shadowChecks`.** The latest collate node in the loaded set whose `shadowChecks` array has an element with this check id (`check`, ordinal ignore case) contributes only when its iteration equals that run's latest select iteration. Several rows in that node collapse with the existing order `finding`, `unverified`, `pass`, `n/a` (`ReviewCheckDetailService.cs:193`). Unknown statuses are ignored. Counts are runs, not rows. `n/a` is `shadowNotApplicable` so it is not dropped and not called unverified. Outcome counts are null under D-3. When `shadowRuns` is non-null they are integers, and `0` means no matching collate row. When collate rows exist and no loaded select candidate has `shadow` (the select query was capped), `shadowRuns` and both rates stay null and the four outcome counts are still integers.
  Rejected: counting `CollateOutput.Shadow` findings as the finding stat (request 3's finding count is the reviewer status); falling back to an older iteration; copying these counts into `Findings` or `RunsWithFindings`.
- **D-5. The history query stays bounded, and it does not grow a new read shape.** `GetAsync` keeps `OutputsContainingAsync` for `CandidateSelection` at `MaxRows` (500), `WindowDays` (90), the viewer's scope, `ItemKey == null`, newest `StartedAt` first (`ReviewCheckDetailService.cs:126-141`, `ReviewCheckStore.cs:34-44`). It adds one second call with `ShadowCheckSelection(id)`, the same bound. That document is `{"shadowChecks":[{"check":"<id>"}]}`, serialized with `ReviewWalk.Json`, the same way `CandidateSelection` is (`ReviewCheckDetailService.cs:199-200`). Two statements, at most 500 select documents plus 500 collate documents. History already needs the select document (the reason text). Collate is parsed with `JsonDocument` and only `shadowChecks[].check` and `shadowChecks[].status` are read. The optional `?run=` walk load stays one run. Real `RunsSelected` is unchanged, including its existing "selected in any iteration" rule (`ReviewCheckDetailService.cs:286-302`). Shadow rates use the latest iteration only.
  Rejected: loading every run graph on the check page; a new jsonb projection method; raising `MaxRows`; one unbounded read of `OutputJson`.
- **D-6. The API adds nullable fields on the existing check DTO. Same route.** `GET /api/review-checks/{id}` stays the route. `ReviewCheckStats` gains optional trailing parameters so `new ReviewCheckStats(0, 0, 0, null, 0, 0, 0, null)` (`ReviewCheckDetailService.cs:257`) still compiles: `ShadowRuns`, `ShadowCandidateRuns`, `CandidateRate`, `ShadowSelectedRuns`, `ShadowSelectedRate`, `ShadowPass`, `ShadowFinding`, `ShadowUnverified`, `ShadowNotApplicable`. `ReviewCheckRecentRun` gains `bool? ShadowSelected = null`: `true` when the latest candidate is shadow-selected, `false` when `shadow` is `true` and `shadowSelected` is `false`, `null` when the property is absent or `shadow` is `false`. `ReviewCheckRunContext` is unchanged. Client `CheckStats` and `CheckRecentRun` in `client/src/api/reviewChecks.ts` gain the same fields as optional. The page treats `null` and `undefined` as none.
  Rejected: a new route; putting shadow counts into `runsSelected` or `findings`; changing `RunContext.Selected` (it remains the real `Selected` flag, which shadow records force false at `ReviewSelectionSteps.cs:830-833`).
- **D-7. The check page shows a second tile group and a Shadow column.** `ReviewCheckPage.tsx` `Stats` (`:147-175`) keeps the six real tiles. A sibling `data-testid="check-shadow-stats"` shows, when any new field is non-null: Shadow runs, Shadow candidates, Candidate rate, Shadow selected, Shadow-selected rate, Pass, Finding, Unverified, n/a. Rates use the existing `percent` helper (`null` renders `n/a`). When every new field is null, that node contains exactly `No shadow record in the last {windowDays} days.` and no `0%`. `RecentRuns` (`:178-218`) gains a Shadow column: `yes`, `no`, or empty from D-6. The Selected column stays the real flag.
  Rejected: replacing the real tiles; a shadow dismissal rate (a shadow finding is not a `ReviewFinding` and has no dismissed status).
- **D-8. `Checks.stories.tsx` stays a proposal mock.** `client/src/stories/review-engine/Checks.stories.tsx:23-28` and the shadow drawer (`:111-119`) draw `selected30d`, precision, and a promote button for a catalogue that is not the check page. This slice does not edit that file or `mockData`. The shipping numbers are D-7.
  Rejected: retargeting `selected30d` at `candidateRate`.
- **D-9. Slice B is a new Backlog card.** Verifier facts and worth are not on this card's implementation. See Later.

## Ground truth

| What request 3 assumes | What `fbd349a91` does |
|---|---|
| Shadow checks run, are recorded, and never post or count | Met. `CheckSelection.Shadow` / `ShadowSelected` (`ReviewSelectionSteps.cs:21-37`, `830-833`). Collate keeps them on `Shadow` / `ShadowChecks` (`ReviewReviewSteps.cs:230-248`, `743-755`) and builds `ReviewFinding` rows only from verified candidates (`:1161-1213`). `VerifyAsync` reads `Candidates` only (`:866`). |
| Dry-run `enableChecks` | Met. Not in this plan. |
| The check page shows how often a shadow check was a candidate and shadow-selected, plus pass / finding / unverified | Open. `History` (`ReviewCheckDetailService.cs:279-308`) counts `Selected == true` only (`:286`, `:302`). Finding counts are `ReviewFinding` rows. The page tiles are the six real numbers (`ReviewCheckPage.tsx:147-175`). |
| Legacy runs with no shadow keys count as zero | They must not. Those documents have no `shadow` property (D-1, D-3). |
| The page loads full run JSON for every run | It loads at most 500 matching top-level `OutputJson` values (`MaxRows` at `ReviewCheckDetailService.cs:131`). This plan adds a second call with the same cap (D-5). |
| Verifier facts and worth are on the shadow finding | They are not. `ShadowFinding` (`ReviewReviewSteps.cs:244-248`) has no facts or worth. Slice B. |

Existing tests affected: extend `ReviewCheckLinksTests.Recent_runs_and_rates_count_selections_and_findings_per_run` (`tests/Antiphon.Tests/Review/ReviewCheckLinksTests.cs:105-133`) and `ReviewCheckPage.test.tsx`. The class has seven `[Test]` methods. The Vitest file has five tests today and six after the none case. No migration, no new route, no operation label, no remote script, no statement budget. Public DTO: additive nullable fields on `ReviewCheckStats` and `ReviewCheckRecentRun` (D-6). `tests/impacted-classes.json` names `ReviewCheckParserTests` and does not name `ReviewCheckDetailService`, `ReviewCheckLinksTests`, or `ReviewCheckPage`. This plan does not change the parser. No owed Final class from that table.

## Exact behaviour

Latest select per run: highest `Iteration`, then highest `Sequence`, among rows that deserialize to a `SelectOutput` candidate with this id. Same ordering the recent-run reason already uses.

Shadow population and rates: D-2 and D-3.

Outcomes: D-4. Status match is ordinal ignore case on `pass`, `finding`, `unverified`, `n/a`.

Real stats stay the formulas at `ReviewCheckDetailService.cs:302-308`. A shadow status does not add to `Findings`, `RunsWithFindings`, `FindingRate`, or `DismissalRate`. `RunsSelected` does not include `shadowSelected`.

`GetAsync` concatenates the two output lists and passes them to `History`. `Selections` keeps ignoring a collate document (its `candidates` are `FindingCandidate`, which does not bind to `CheckSelection`). Collate reading ignores a select document.

Page: D-7. `RunContextLine` (`CheckLink.tsx:12-18`) is unchanged, so a shadow check with `selected: false` still says `not selected` on the single-run line. The Shadow column and the shadow tiles are the shadow surface.

## Slices

### S1-red — failing witness, committed before the fix

Add the D-6 fields with their default nulls, and `ShadowCheckSelection`, so the test compiles. Do not compute the rates in `History`. Do not change `GetAsync`, the page, `ReviewSelectionSteps.cs`, or `ReviewReviewSteps.cs`.

Extend `Recent_runs_and_rates_count_selections_and_findings_per_run`. Keep runs `a`, `b`, `c` and their finding rows. Build `a`, `b`, `c` through the existing `Selection` helper so `ToJson` writes `"shadow":false`. Add:

- `d` at `now.AddHours(-4)`: `Shadow = true`, `ShadowSelected = true`, `Selected = false`, probability `0.91`, reason `glob matched db/m.sql; applies p=0.91`. Collate row, iteration 1, sequence 9, `ReviewWalk.ToJson` of a `CollateOutput` whose `ShadowChecks` are `("shadow-data", "DATA_CHECK", "pass", "clean")` and `("shadow-data", "DATA_CHECK", "finding", "drops a column")`.
- `e` at `-5h`: `Shadow = true`, `ShadowSelected = false`, reason `no trigger matched`.
- `g` at `-7h`: `Shadow = true`, `ShadowSelected = true`, probability null, reason `glob matched db/m.sql; refused by every entry, included`.
- `f` at `-6h`: raw JSON with no `shadow` key, the `ReviewCheckStoreTests.Select` shape for id `DATA_CHECK`, `selected: false`, reason `no trigger matched`.

Update the recent-id assertion to `[c, b, a, d, e, f, g]`. Leave the existing `RunsSelected`, `RunsWithFindings`, `FindingRate`, `Findings`, and `DismissalRate` assertions as they are (`2`, `1`, `0.5`, `2`, `0.5`). `d` and `g` are not `Selected`, so `RunsSelected` stays 2.

Then, in this order:

1. `stats.CandidateRate.ShouldBe(2.0 / 6.0);` — population `{a,b,c,d,e,g}`, candidates `{d,g}`. This is the first failing assertion. On the red commit the actual value is null.
2. `stats.ShadowRuns.ShouldBe(6);`
3. `stats.ShadowCandidateRuns.ShouldBe(2);`
4. `stats.ShadowSelectedRuns.ShouldBe(2);`
5. `stats.ShadowSelectedRate.ShouldBe(1.0);`
6. `stats.ShadowPass.ShouldBe(0);`
7. `stats.ShadowFinding.ShouldBe(1);`
8. `stats.ShadowUnverified.ShouldBe(0);`
9. `stats.ShadowNotApplicable.ShouldBe(0);`
10. Recent `d` `ShadowSelected` true, `e` false, `g` true, `a` and `f` null.
11. `ReviewCheckDetails.ShadowCheckSelection("DATA_CHECK").ShouldBe("{\"shadowChecks\":[{\"check\":\"DATA_CHECK\"}]}");`
12. A second `History` call whose only output is `f`'s raw JSON: `legacyStats.CandidateRate.ShouldBeNull();` and `legacyStats.ShadowFinding.ShouldBeNull();` and `legacyStats.ShadowRuns.ShouldBeNull();`.

`ReviewCheckPage.test.tsx`: add display numbers to the shared fixture. These are not the server population. `percent` is `Math.round(rate * 100)`, so `candidateRate: 0.2` renders `20%` and `shadowSelectedRate: 1` renders `100%`. The fixture is `shadowRuns: 5`, `shadowCandidateRuns: 1`, `candidateRate: 0.2`, `shadowSelectedRuns: 1`, `shadowSelectedRate: 1`, `shadowPass: 0`, `shadowFinding: 1`, `shadowUnverified: 0`, `shadowNotApplicable: 0`, and one recent run `shadowSelected: true`. In `the page shows the definition...`, after the existing `25%` and `50%` assertions, add `expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('20%')` and `toHaveTextContent('Shadow-selected rate')` and `toHaveTextContent('100%')`, then `expect(screen.getByTestId('check-recent-runs')).toHaveTextContent('Shadow')`. That `20%` expectation is the first client failure: the test id is absent.

Add `a check with no shadow record does not show a zero rate`. It must not mutate the shared `detail`. Its handler returns stats with every new field `null`. Assert `check-shadow-stats` has text `No shadow record in the last 90 days.` and that node has no `0%`.

Add the optional fields to `client/src/api/reviewChecks.ts` in this commit so the fixture typechecks. Do not render them yet.

### S1 — compute and show the rates

`ReviewCheckDetailService.cs`: implement D-1 through D-7 in `History` and the second `OutputsContainingAsync` in `GetAsync`. `ReviewCheckPage.tsx`: the shadow tiles and the Shadow column.

Files touched: `server/Application/Review/ReviewCheckDetailService.cs`, `tests/Antiphon.Tests/Review/ReviewCheckLinksTests.cs`, `client/src/api/reviewChecks.ts`, `client/src/features/review/checks/ReviewCheckPage.tsx`, `client/src/features/review/checks/ReviewCheckPage.test.tsx`.

Files not touched: `ReviewSelectionSteps.cs` (read `Record` and the select loop only), `ReviewReviewSteps.cs` (read `CollateOutput`, `ShadowCheckResult`, and the collate assignment only), `ReviewService.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewIdentity*`, `ReviewViewer.cs`, `ReviewStateTemplate.cs`, `Checks.stories.tsx`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`.

## Performance budget

Selection: `/*/*/ReviewCheckLinksTests/*` (seven TUnit methods, one class) and one Vitest file through `scripts/antiphon test-client` (six tests) with app typecheck `client/tsconfig.app.json` and lint `client/src/features/review/checks`. No other project.

No measured p95 on `fbd349a91` for this class or this Vitest file. Server `EstimatedMinutes` 14 is provisional, taken from the same shape as CARD-2337's one-class `Antiphon.Tests` row (cold build plus the class). Client `EstimatedMinutes` 6 is provisional, taken from CARD-2388's one-file `test-client` row. If a row's observed wall exceeds 30 minutes, Code files a Debug task with the timing and does not raise the column to hide it.

Phases: the history test builds select and collate JSON in memory and calls `History`. It opens no schema, starts no host, and runs no migration. The `Antiphon.Tests` assembly setup may start the shared Postgres fixture once per checkpoint process; that cost is assembly setup, outside this class. Build time and slot wait are outside the test body. The client row is typecheck, then lint, then Vitest. No AppHost and no browser.

Recording: the checkpoint receipt for each row. Slot wait stays on the receipt's slot fields, not inside `EstimatedMinutes`.

Timeouts: no explicit row timeout and no `totalTimeoutOverrideReason`. Derived row ceiling is `max(15, 3 * EstimatedMinutes)`: 42 minutes for each server row, 18 for each client row. Derived total for the four rows (40 minutes) is `max(30, 2 * 40 + 10)` = 90 minutes. These are the importer defaults, not a measured 2x p95. The test body has no `2x` sample because it was not timed on this SHA. Repeat proof: none after green.

## Checkpoints

The closed rows are this table. `Min` is the executed count. A failed test counts as executed. There are no `[Arguments]` rows. CP-1 and CP-2 differ in `After`, so each has its own build. A zero-test TRX is not a red witness. CP-1's failed test is `Recent_runs_and_rates_count_selections_and_findings_per_run`, and its first failing assertion is `stats.CandidateRate.ShouldBe(2.0 / 6.0)`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2373-red/` | shadow-stats-red | `/*/*/ReviewCheckLinksTests/*` | V-1 | 7 executed, 6 passed, 1 failed, 0 skipped, exit 1 | 7 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2373/` | shadow-stats-green | `/*/*/ReviewCheckLinksTests/*` | V-1, V-2, V-3, V-4, V-5 | 7 executed, 7 passed, 0 failed, 0 skipped, exit 0 | 7 | 14 |
| CP-3 | S1-red | n/a | shadow-page-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/checks src/features/review/checks/ReviewCheckPage.test.tsx` | V-6, V-7 | typecheck and lint passed; 6 tests, 4 passed, 2 failed, exit 1; first failure `expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('20%')` | n/a | 6 |
| CP-4 | S1 | n/a | shadow-page-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/checks src/features/review/checks/ReviewCheckPage.test.tsx` | V-6, V-7 | `CLIENT TESTS EXIT CODE: 0`; 6 passed, 0 failed | n/a | 6 |

V-1 is the candidate rate `2/6` and the first assertion. V-2 is shadow-selected `2/2`. V-3 is finding ranked above pass. V-4 is the legacy call staying null. V-5 is `RunsSelected` 2 and `Findings` 2. V-6 is the `20%` tile. V-7 is the none sentence.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2373-shadow-check-statistics-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot, including the command rows. Do not wrap those rows in another `build-slot`. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above end in a forward slash. Neither output path contains the substring `ref`.

### Cost

- Ordinary floor (Code) = 14 + 14 + 6 + 6 = **40 minutes** estimated. `--expect-about` for Code is 80 minutes (40 plus 40 minutes of authoring). Code does not pay the PC floor.
- PC floor (Mutation) = **168 minutes** estimated, unmeasured. Six controls, each a red phase and a restored green phase, each phase the server row's 14 minutes because the `Antiphon.Tests` build dominates. 12 × 14 = 168. A mutant loop re-leases per build. Method scope does not save the build.
- The new assertions allocate no process. Setup is in-memory JSON. The client row starts node for typecheck, lint, and Vitest, bounded by that command.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. Each control edits `ReviewCheckDetails.History` (or the status rank it uses) and runs only:

`scripts/antiphon build-slot --label pc -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter "/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run*"`

A build failure or zero tests is not a positive-control red. The red is exit 1 on that method. Restore before the green run. Do not batch them.

- **PC-1, legacy is none.** Treat a missing `shadow` property as `shadow: false` and include that run in `ShadowRuns`. Red: `legacyStats.CandidateRate.ShouldBeNull()` receives `0`. Restore. Green: null, exit 0.
- **PC-2, shadow-selected is not RunsSelected.** Add `shadowSelected` runs to the real selected set. Red: `stats.RunsSelected.ShouldBe(2)` receives `4`. Restore. Green: `2`, exit 0.
- **PC-3, candidate denominator.** Divide candidate rate by `shadowCandidateRuns`. Red: `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `1`. Restore. Green: `2/6`, exit 0.
- **PC-4, trigger miss.** Count `no trigger matched` as a candidate. Red: `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `3/6`. Restore. Green: `2/6`, exit 0.
- **PC-5, shadow status is not Findings.** Add `ShadowFinding` to `Findings`. Red: `stats.Findings.ShouldBe(2)` receives `3`. Restore. Green: `2`, exit 0.
- **PC-6, rank.** Prefer `pass` over `finding`. Red: `stats.ShadowFinding.ShouldBe(1)` receives `0`. Restore. Green: `1`, exit 0.

## Restart and migration

No migration (D-1). No runner deploy. No settings key. No change to posting, gates, or fix verification. The server must restart before `GET /api/review-checks/{id}` returns the new fields, and the built client bundle must be rebuilt before the page shows them. A master land does not restart a host by itself. Verify the running server separately after activation.

## Later

Slice B, verifier facts and worth on shadow findings, belongs on a new Backlog card and not on CARD-2373. `ShadowFinding` has no facts or worth fields (`ReviewReviewSteps.cs:244-248`), and `VerifyAsync` scores `CollateOutput.Candidates` only (`:866`), which is how `7954bfb` keeps a shadow finding out of `ReviewFinding`, posting, and gates. A non-posting shadow verify has to change that path. This plan does not, and that path sits beside the in-flight review methods this dispatch was told not to edit. Request 3's counts are slice A. The worth sentence should move to the new card: score facts and worth onto the shadow finding, store them on the collate JSON, and keep them off `ReviewFinding`, posting, fix verification, and gates. Do not file that card from this task. CARD-2373 stays open until that card exists, so the worth sentence is not dropped when slice A lands.

## Overlap

Read, not edited: `ReviewSelectionSteps.SelectChecksAsync` and `Record` (`ReviewSelectionSteps.cs:114-235`, `830-833`); `ReviewReviewSteps.CollateAsync` shadow split and `ShadowFindingsAsync` (`ReviewReviewSteps.cs:561-566`, `743-755`, `816-855`); `VerifyAsync` (`:864-866`) to confirm it does not see shadow findings. Not read for this slice: `ReviewService.RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewIdentity*`, `ReviewViewer.cs`, `ReviewStateTemplate.cs`.
