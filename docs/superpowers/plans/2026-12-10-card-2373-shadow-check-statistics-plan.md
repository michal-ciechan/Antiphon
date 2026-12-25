# CARD-2373 — per-check shadow statistics

Plan date: 2026-12-10. Card CARD-2373 (Antiphon board, GitHub #210, read-only public page). Stage: TestDesign appended below. Decisions D-1 through D-9 and slices S1-red and S1 are unchanged. This plan has one `### Checkpoints` heading, inside Verification design.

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

Existing tests affected: extend `ReviewCheckLinksTests.Recent_runs_and_rates_count_selections_and_findings_per_run` (`tests/Antiphon.Tests/Review/ReviewCheckLinksTests.cs:105-133`) and `ReviewCheckPage.test.tsx`. The class has seven `[Test]` methods today. Verification design adds `The_containment_read_is_bounded_at_500_rows_and_90_days`, so the checkpoint Min is 8. The Vitest file has five tests today and six after the none case. No migration, no new route, no operation label, no remote script, no statement budget. Public DTO: additive nullable fields on `ReviewCheckStats` and `ReviewCheckRecentRun` (D-6). `tests/impacted-classes.json` names `ReviewCheckParserTests` and does not name `ReviewCheckDetailService`, `ReviewCheckLinksTests`, or `ReviewCheckPage`. This plan does not change the parser. No owed Final class from that table.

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

Selection: `/*/*/ReviewCheckLinksTests/*` (eight TUnit methods after the bound method, one class) and one Vitest file through `scripts/antiphon test-client` (six tests) with app typecheck `client/tsconfig.app.json` and lint `client/src/features/review/checks`. No other project.

No measured p95 on `fbd349a91` for this class or this Vitest file. Server `EstimatedMinutes` 14 is provisional, taken from the same shape as CARD-2337's one-class `Antiphon.Tests` row (cold build plus the class). Client `EstimatedMinutes` 6 is provisional, taken from CARD-2388's one-file `test-client` row. If a row's observed wall exceeds 30 minutes, Code files a Debug task with the timing and does not raise the column to hide it.

Phases: the history test builds select and collate JSON in memory and calls `History`. It opens no schema, starts no host, and runs no migration. The `Antiphon.Tests` assembly setup may start the shared Postgres fixture once per checkpoint process; that cost is assembly setup, outside this class. Build time and slot wait are outside the test body. The client row is typecheck, then lint, then Vitest. No AppHost and no browser.

Recording: the checkpoint receipt for each row. Slot wait stays on the receipt's slot fields, not inside `EstimatedMinutes`.

Timeouts: no explicit row timeout and no `totalTimeoutOverrideReason`. Derived row ceiling is `max(15, 3 * EstimatedMinutes)`: 42 minutes for each server row, 18 for each client row. Derived total for the four rows (40 minutes) is `max(30, 2 * 40 + 10)` = 90 minutes. These are the importer defaults, not a measured 2x p95. The test body has no `2x` sample because it was not timed on this SHA. Repeat proof: none after green.

## Verification design

Appended by TestDesign. Decisions D-1 through D-9 and slices S1-red and S1 are unchanged. S1-red's assertion order and the primary expected numbers stay. Code adds the arrange rows, the History calls after assertion 12, and `The_containment_read_is_bounded_at_500_rows_and_90_days` in that same commit so the guards below are reachable. On S1-red that new method fails. Do not weaken it to keep CP-1 at one failure. This is the only `### Checkpoints` heading. Payloads for the new method and the new client test are unbound until Code writes them: binding required after Code.

### Inspection

| Bodies read | Boundary |
|---|---|
| `ReviewCheckLinksTests` (lines 1–169). `[Category("Unit")]`, seven `[Test]` methods, no `[Arguments]`. `Recent_runs_and_rates_count_selections_and_findings_per_run` (105–134) calls `History` with three `Selection` rows. `Selection` (166–168) goes through `ReviewWalk.ToJson`, which writes `"shadow":false`. | V-1 through V-5, V-8 through V-14, V-16, V-18 on that method. R-13 on the other six methods. The new bound method is an eighth `[Test]`. |
| `ReviewCheckPage.test.tsx` (lines 1–149), five tests. Shared `detail.stats` is the six real fields (59). `percent` is not applied to a shadow rate yet. | V-6, V-7, V-17 on the page test and the new none test. R-13 on the other four tests. |
| `ReviewCheckPage.tsx` `percent` (16), `Stats` (147–175), `RecentRuns` (178–218). `RunContextLine` (`CheckLink.tsx` 12–18) says `selected` or `not selected` from the real flag. | V-6, V-7, V-17. The run-context line is not a shadow surface. |
| `reviewChecks.ts` `CheckRecentRun` (20–32) and `CheckStats` (34–43). The new fields are absent. | V-16. Optional fields, so a stats object that omits them still typechecks. |
| `ReviewCheckDetailService.GetAsync` (133–178), `History` (280–309), `Read` (357–368), `WindowDays` (126), `MaxRows` (131), `CandidateSelection` (199–200). `ReviewCheckStats` (32–33) and `ReviewCheckRecentRun` (23–24) have no shadow fields yet. `History` counts `Selected == true` only. | V-15 is the caller of the store. V-1 through V-5 and V-8 through V-14 are `History`. The 8-argument constructor at line 257 must keep compiling (V-16). |
| `ReviewCheckStore.OutputsContainingAsync` (34–44) applies `since` and `Take`. `ReviewCheckStoreTests` (23–52, `Select` at 74–78) already proves that against PostgreSQL. Its `Select` JSON has no `shadow` key. | Not a new row. The persistence recipient of `since` and `take`. V-4's document is that shape with id `DATA_CHECK`. |
| `ReviewSelectionSteps` early `Record` writes (136–144), the applies list (147–148), and `Record` (830–833), which forces `Selected` false when `Shadow` is true. | The reason classes in V-1 and V-18. Not edited. |
| `CollateOutput.ShadowChecks` (212–238), `ShadowCheckResult` (248), assignment (743–755). `ReviewWalk.Json` (148–152) uses `WhenWritingNull`, so a false bool is still written. | V-3, V-10, V-13, V-14 read stored collate JSON. Not edited. |
| `Checks.stories.tsx` (23–28, 111–119) and `mockData.ts` `selected30d` / `precision` / Promote. The page does not import them. | V-17 is a canary on the page. The files stay unread by production. |
| `InMemoryReviewStore.RunsAsync` and `IReviewCheckStore`. `LoadLocal` (121–128) with `IncludeSeeds` default true. `LoadInstance` (392–400) returns immediately when `InstanceChecksPath` is null. | The bound method's doubles. No new product seam. |

### Delivery inventory

No new queue and no session input. There is no UserPrompt transcript. A request row, a queue insert, and an ack are not receipts.

The new read is the second jsonb containment on the existing `GET /api/review-checks/{id}`. The producer is `GetAsync`. The destination is `History`, then `ReviewCheckStats` on that response, then `check-shadow-stats` on the page. The persistence boundary is the existing `OutputJson` jsonb. Recovery is the next GET. Nothing is enqueued.

Substitute for the SQL cap: the bound method records the `take` and `since` arguments. `ReviewCheckStoreTests` remains the PostgreSQL recipient that applies those arguments. This design does not insert 501 rows. Substitute for the HTTP body: the Vitest handler returns the fixture. Busy, already-eligible, and enqueue-failure cases do not apply.

### Test recipe

Classification of both server methods: Unit, the class category. No `[Category("Slow")]`, no Integration, no `[Arguments]`, no `[Timeout]`. Each method executes once. Neither starts a git, dotnet, shell, or phone-home process.

`Recent_runs_and_rates_count_selections_and_findings_per_run` keeps S1-red's runs `a` through `g`, the finding rows, the recent-id order `[c, b, a, d, e, f, g]`, and assertions 1–12. `f` is this document and nothing else (the store test's `Select` shape, no `shadow` key):

`{"sources":"seed","problems":[],"candidates":[{"id":"DATA_CHECK","title":"t","category":"c","severity":"Major","probability":0.9,"selected":false,"reason":"no trigger matched"}]}`

Add these rows to that same output list. They must not change assertions 1–12.

- Run `a`, iteration 1, sequence 1, earlier than the helper's sequence 2: `Shadow` true, `ShadowSelected` true, `Selected` false, probability 0.91, reason `glob matched db/m.sql; applies p=0.91`.
- One row whose `OutputJson` is `{`, and one whose `OutputJson` is empty. Each row has its own run id, and neither id is in the `runs` list passed to `History`. The recent-id assertion therefore stays `[c, b, a, d, e, f, g]` when a mutant counts those rows.
- Run `e`, iteration 2, sequence 9: `ReviewWalk.ToJson` of a `CollateOutput` whose only `ShadowChecks` entry is `("shadow-data", "DATA_CHECK", "unverified", "late")`. Run `e`'s select stays iteration 1.

After assertion 12, in this order:

1. Recent `b` and `c` `ShadowSelected` null. `a`, `b`, and `c` are `shadow: false`. `f` has no property.
2. `new ReviewCheckStats(90, 2, 1, 0.5, 2, 1, 0, 0.5)` has null `ShadowRuns`, `ShadowCandidateRuns`, `CandidateRate`, `ShadowSelectedRuns`, `ShadowSelectedRate`, `ShadowPass`, `ShadowFinding`, `ShadowUnverified`, and `ShadowNotApplicable`. A `ReviewCheckRecentRun` built with the existing positional arguments has null `ShadowSelected`.
3. `zeroCandidates`: one shadow run, `ShadowSelected` false, reason exactly `no trigger matched`. Assert, in this order, `ShadowRuns` 1, `ShadowCandidateRuns` 0, `CandidateRate` `0.0`, then `ShadowSelectedRate` null, then the four outcome counts 0. `CandidateRate` is `0.0` because its denominator `shadowRuns` is 1. `ShadowSelectedRate` is null because its denominator `shadowCandidateRuns` is 0.
4. `zeroSelected`: one shadow run, `ShadowSelected` false, probability 0.10, reason `glob matched db/m.sql; applies p=0.10`. `CandidateRate` 1.0, `ShadowSelectedRuns` 0, `ShadowSelectedRate` 0.0, outcome counts 0.
5. `outcomes`: three shadow-selected runs, each with one collate row at the select iteration. `u` has check `data_check` and status `Unverified`. `n` has check `DATA_CHECK` and status `n/a`. `m` has check `DATA_CHECK` and status `maybe`. Assert `ShadowNotApplicable` 1, then `ShadowUnverified` 1, then `ShadowPass` 0 and `ShadowFinding` 0. `ShadowRuns` 3 and both rates 1.
6. `reasons`: `q` is shadow, `ShadowSelected` false, reason `severity Major cannot clear round 1's bar (Major)`. `s` is shadow-selected, probability null, reason `glob matched db/m.sql; shadow selection unavailable`. `t` is shadow-selected, probability null, reason `glob matched db/m.sql; selection unavailable, included`. Assert `CandidateRate` `2.0/3.0` first, before `ShadowRuns`, `ShadowCandidateRuns`, `ShadowSelectedRuns`, and `ShadowSelectedRate`, so a rate mutant fails there. Then `ShadowRuns` 3, `ShadowCandidateRuns` 2, `ShadowSelectedRuns` 2, `ShadowSelectedRate` 1.0.
7. `capped`: `f`'s document plus a same-run, same-iteration collate whose status is `finding`. `ShadowRuns`, `CandidateRate`, and `ShadowSelectedRate` are null. `ShadowFinding` is 1. The other three outcome counts are 0.

`The_containment_read_is_bounded_at_500_rows_and_90_days` builds `ReviewCheckDetailService` with `config: null`, a `ReviewCheckCatalogue` on default `ReviewSettings`, an `InMemoryReviewStore`, a recording `IReviewCheckStore`, `new ReviewReadScope(null!, Options.Create(new ReviewSettings()), null!)`, `new ReviewViewer("tester", null, [])`, `Options.Create(new ReviewReviewerSettings())`, and a `TimeProvider` whose `GetUtcNow` is `2026-12-10T12:00:00Z`. `GetAsync` does not touch `config` when `LoadLocal` returns `SEED-0001`. The store returns one select row for `CandidateSelection("SEED-0001")` (`Shadow` true, `ShadowSelected` true, `Selected` false, reason `glob matched db/m.sql; applies p=0.91`, iteration 1) and one collate row for `ShadowCheckSelection("SEED-0001")` (same run, iteration 1, status `pass`). Seed that run. Findings are empty. Do not compute the expected instant from `WindowDays`. The literal since is `2026-09-11T12:00:00Z`. The literal take is 500.

Assertion order:

1. The first containment call is `CandidateSelection("SEED-0001")`, take 500, since `2026-09-11T12:00:00Z`.
2. There are two containment calls. The second is `ShadowCheckSelection("SEED-0001")`, take 500, that same since.
3. `FindingsAsync` was called once, take 500, that same since.
4. `stats.WindowDays` is 90. `ShadowRuns` is 1. `ShadowPass` is 1. `CandidateRate` is 1. `RunsSelected` is 0.

The client file stays at six tests. In the shared fixture add the plan's shadow numbers and a second recent run with `shadowSelected: false` and `selected: false`. In `the page shows the definition...`, after the existing `25%` and `50%` lines, assert `check-stats` does not contain `20%`, then the plan's `check-shadow-stats` lines (`20%`, `Shadow-selected rate`, `100%`) and that `check-recent-runs` contains `Shadow`, `yes`, and `no`. Then assert `check-page` contains neither `Promote to active` nor `selected30d`. `a check with no shadow record does not show a zero rate` does not mutate the shared `detail`. Its first render uses null for every new field. Its second render uses a `CheckStats` object that omits the new fields. Both renders show `No shadow record in the last 90 days.` and that node has no `0%`.

### Proves it works now

| ID | Recipe / variant / case | Oracle, reachability, classification |
|---|---|---|
| V-1 | Primary. Population `{a,b,c,d,e,g}`. Candidates `{d,g}`. Case `Recent_runs_and_rates_count_selections_and_findings_per_run`, assertion 1. | `CandidateRate` is `2.0/6.0`. Unfixed red: the value is null. Unit. |
| V-2 | Same call, assertions 2–5. | `ShadowRuns` 6, `ShadowCandidateRuns` 2, `ShadowSelectedRuns` 2, `ShadowSelectedRate` 1.0. Unit. |
| V-3 | Run `d`'s collate has `pass` and `finding` at iteration 1. Assertions 6–7. | `ShadowPass` 0, `ShadowFinding` 1. Unit. |
| V-4 | Second `History` call, only `f`. Assertion 12. | `CandidateRate`, `ShadowFinding`, and `ShadowRuns` are null. Unit. |
| V-5 | The finding rows on `a` only. `d` and `g` are not `Selected`. | `RunsSelected` 2, `RunsWithFindings` 1, `FindingRate` 0.5, `Findings` 2, `DismissalRate` 0.5. Unit. |
| V-6 | Page fixture. `candidateRate` 0.2, `shadowSelectedRate` 1, real rates 0.25 and 0.5. One recent run `shadowSelected` true, one false. | `check-shadow-stats` shows `20%`, `Shadow-selected rate`, and `100%`. `check-recent-runs` shows `Shadow`, `yes`, and `no`. `check-stats` shows `25%` and `50%` and does not show `20%`. Client. Unfixed red: `check-shadow-stats` is absent. |
| V-7 | None test. Null fields, then a `CheckStats` that omits the new fields. | Both renders are exactly the none sentence for 90 days, and that node has no `0%`. Client. Unfixed red: the node is absent. |
| V-8 | Run `a`'s sequence-1 shadow-selected row, then the real sequence-2 row. | `CandidateRate` stays `2/6`. Recent `a`, `b`, `c`, and `f` have null `ShadowSelected`. `d` true, `e` false, `g` true. Unit. |
| V-9 | `{` and `""` are in the primary list. | The call returns. `ShadowRuns` stays 6 and `CandidateRate` stays `2/6`. Unit. |
| V-10 | Run `e`'s collate is iteration 2. Its select is iteration 1. | `ShadowUnverified` is 0. Unit. |
| V-11 | `zeroCandidates`. | `ShadowRuns` 1, `ShadowCandidateRuns` 0, `CandidateRate` `0.0`, `ShadowSelectedRate` null, outcome counts 0. Unit. |
| V-12 | `zeroSelected`. | `CandidateRate` 1.0, `ShadowSelectedRate` 0.0. Unit. |
| V-13 | `outcomes`. Check id `data_check`, status `Unverified`, plus `n/a` and `maybe`. | `ShadowNotApplicable` 1, `ShadowUnverified` 1, `ShadowPass` 0, `ShadowFinding` 0. Unit. |
| V-14 | `capped`. No `shadow` property, plus a matching collate `finding`. | Rates null. `ShadowFinding` 1. Other outcome counts 0. Unit. |
| V-15 | `The_containment_read_is_bounded_at_500_rows_and_90_days`. | Two containment calls, take 500, since `2026-09-11T12:00:00Z`, candidate document then shadow document. Findings once, same bound. `WindowDays` 90, `ShadowRuns` 1, `ShadowPass` 1, `CandidateRate` 1, `RunsSelected` 0. Unfixed red: one containment call. Unit. |
| V-16 | 8-argument `ReviewCheckStats` and the existing `ReviewCheckRecentRun` arguments. Client omit object in V-7. | Every new server field is null. The omit object typechecks. Unit, and client typecheck. |
| V-17 | The page render. | `check-page` does not contain `Promote to active` or `selected30d`. Client. |
| V-18 | `reasons`. | `q` is outside the candidates. `s` and `t` are inside. `CandidateRate` is `2.0/3.0`. Unit. |

### Guards the regression

- R-1: a document with no `shadow` property is none, not zero, on the server and on the page. V-4 and V-7.
- R-2: `RunsSelected`, `Findings`, and the real tiles stay on the real formulas. V-5 and V-6.
- R-3: candidate rate divides by the shadow population. Selected rate divides by the candidates. A zero denominator is null. A zero numerator is `0.0`. V-1, V-2, V-11, V-12.
- R-4: `no trigger matched` and a `severity ` reason are not candidates. A null probability with `shadowSelected` true, including both unavailable reasons, is a candidate. V-1 and V-18.
- R-5: `finding` outranks `pass`. V-3.
- R-6: both containment calls use take 500 and since `2026-09-11T12:00:00Z`, and the collate row reaches `History`. V-15.
- R-7: a later real selection wins over an earlier shadow selection. V-8.
- R-8: malformed and empty JSON are skipped. V-9.
- R-9: the matching iteration's status is counted ordinal-ignore-case. `n/a` is not unverified. `maybe` is ignored. A collate on another iteration is ignored. V-10 and V-13.
- R-10: a collate outcome still counts when no loaded select has a `shadow` property. V-14.
- R-11: the old constructor and a client stats object that omits the new fields still mean none. V-16.
- R-12: the page does not render the story mock. V-17.
- R-13: the other six server methods and the four unedited client tests stay green.

### Guard inventory

| ID | Decision and guard | Control |
|---|---|---|
| G-1 | D-3. A missing `shadow` property is not a shadow run. | PC-1 |
| G-2 | D-5 and D-6. `shadowSelected` does not increment `RunsSelected`. | PC-2 |
| G-3 | D-2. Candidate rate divides by `shadowRuns`, not by `shadowCandidateRuns`. | PC-3 |
| G-4 | D-2. `no trigger matched` is not a candidate. | PC-4 |
| G-5 | D-4. A shadow status does not increment `Findings`. | PC-5 |
| G-6 | D-4. `finding` outranks `pass`. | PC-6 |
| G-7 | D-5. Containment `take` is 500. | PC-7 |
| G-8 | D-5. Containment `since` is now minus 90 days, and the reported window is 90. | PC-8 |
| G-9 | D-5. The collate list is passed into `History`. | PC-9 |
| G-10 | D-2. The latest iteration wins when an earlier one was shadow-selected and a later one is real. | PC-10 |
| G-11 | D-1. Malformed and empty JSON are not runs. | PC-11 |
| G-12 | D-2. `shadowRuns` above 0 and `shadowCandidateRuns` 0 yields `CandidateRate` `0.0`, not null. | PC-12 |
| G-13 | D-2. A zero selected numerator over a positive denominator is `0.0`, not null. | PC-13 |
| G-14 | D-4. `n/a` is not unverified. | PC-14 |
| G-15 | D-4. `Unverified` counts, ordinal ignore case. | PC-15 |
| G-16 | D-4. A collate whose iteration is not the latest select iteration is ignored. | PC-16 |
| G-17 | D-4. Outcome counts stay integers when the select has no `shadow` property. | PC-17 |
| G-18 | D-2. `g`, shadow-selected with a null probability, stays a candidate. | PC-18 |
| G-19 | D-2. A reason that starts with `severity ` is not a candidate. | PC-19 |
| G-20 | D-3. The page renders the none sentence, not `0%`, for null and for an omitted field. | PC-20 |
| G-21 | D-7. The real tiles do not show the shadow percent. | PC-21 |
| G-22 | D-4. Status `maybe` is ignored. | PC-22 |
| G-23 | D-2. `shadow selection unavailable` and `selection unavailable, included` stay candidates. | PC-23 |
| G-24 | D-6. `shadow: false` stores recent `ShadowSelected` null, not false. | PC-24 |
| G-25 | D-2. `shadowCandidateRuns` 0 yields `ShadowSelectedRate` null, not `0.0`. | PC-25 |

guards=25, mapped=25, missing=0, duplicate PC maps=0.

The 8-argument constructor default and the story file are not rows in that inventory. `History` overwrites the placeholder stats before the response is returned, so a default of 0 is not what the page receives. V-16 still asserts the default is null. The story file is outside the edit set. V-17 fails if the page renders its copy.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs every control after land, on the landed SHA, one at a time. Each control is baseline, compiling edit, red, restore, green. A fresh build for each phase. Local inherited execution only. Zero executed tests, a compile error, or a failure at an earlier assertion than the one named here is not that control's red. Restore every edit before the next control. Do not batch them.

The bound method and the client test do not exist yet. Their classification is `binding-missing` until Code binds the file, the inserted lines, and the assertion text.

| PC | Variant | Compiling defect and reachability | Oracle |
|---|---|---|---|
| PC-1 | v1 | G-1. On the History call whose selects have no `shadow` property, count that document as `shadow: false`. The primary call still has shadow properties, so assertions 1–11 stay green. | `legacyStats.CandidateRate.ShouldBeNull()` receives `0`. |
| PC-2 | v1 | G-2. Add runs with `shadowSelected` true to the real selected set. `d` and `g` qualify. `a`'s earlier row must not be counted twice. | `stats.RunsSelected.ShouldBe(2)` receives `4`. |
| PC-3 | v1 | G-3. Divide candidate rate by `shadowCandidateRuns`. | `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `1`. |
| PC-4 | v1 | G-4. Count reason `no trigger matched` as a candidate. `e` joins `{d,g}`. | `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `3.0/6.0`. |
| PC-5 | v1 | G-5. Add `ShadowFinding` to `Findings`. | `stats.Findings.ShouldBe(2)` receives `3`. |
| PC-6 | v1 | G-6. Prefer `pass` over `finding` on run `d`. | `stats.ShadowPass.ShouldBe(0)` receives `1`. Assertion 6 fails before assertion 7. |
| PC-7 | v1 | G-7. Set `MaxRows` to 5000. | The first containment call's take `ShouldBe(500)` receives `5000`. |
| PC-8 | v1 | G-8. Set `WindowDays` to 30. | The first containment call's since `ShouldBe` the `2026-09-11T12:00:00Z` literal and receives `2026-11-10T12:00:00Z`. |
| PC-9 | v1 | G-9. Keep both store calls, and pass only the select list to `History`. | `stats.ShadowPass.ShouldBe(1)` receives `0`. |
| PC-10 | v1 | G-10. Choose the earliest iteration and sequence. Run `a` becomes a candidate. | `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `3.0/6.0`. |
| PC-11 | v1 | G-11. When `Read` returns null, synthesize a `shadow: false` candidate for this id. `{` and `""` both qualify. Their run ids are outside `runs`, so the recent-id assertion stays green. | `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `2.0/8.0`. |
| PC-12 | v1 | G-12. When `shadowCandidateRuns` is 0, set `CandidateRate` to null. | The `zeroCandidates` `CandidateRate.ShouldBe(0.0)` receives null. This assertion is before `ShadowSelectedRate`. |
| PC-13 | v1 | G-13. When `shadowSelectedRuns` is 0, set `ShadowSelectedRate` to null. | The `zeroSelected` `ShadowSelectedRate.ShouldBe(0.0)` receives null. |
| PC-14 | v1 | G-14. Count status `n/a` as unverified. | The `outcomes` `ShadowNotApplicable.ShouldBe(1)` receives `0`. |
| PC-15 | v1 | G-15. Compare status with ordinal case sensitivity. `Unverified` misses. | The `outcomes` `ShadowUnverified.ShouldBe(1)` receives `0`. |
| PC-16 | v1 | G-16. Ignore the iteration match and count run `e`'s iteration-2 collate. | The primary `ShadowUnverified.ShouldBe(0)` receives `1`. |
| PC-17 | v1 | G-17. When no select has a `shadow` property, set the four outcome counts to null. | The `capped` `ShadowFinding.ShouldBe(1)` receives null. |
| PC-18 | v1 | G-18. Require a non-null probability before a row is a candidate. `g` drops. `d` remains. | `stats.CandidateRate.ShouldBe(2.0 / 6.0)` receives `1.0/6.0`. |
| PC-19 | v1 | G-19. Do not exclude a reason that starts with `severity `. `q` joins `s` and `t`. | The `reasons` `CandidateRate` `ShouldBe(2.0 / 3.0)` receives `1.0`. That assertion is first on that call. |
| PC-20 | v1 | G-20. When `candidateRate` is null or omitted, render `0%` inside `check-shadow-stats` and keep the none sentence. | The none test's node-has-no-`0%` assertion fails. The none-sentence assertion before it passes. |
| PC-21 | v1 | G-21. Also render the shadow `20%` inside `check-stats`. | `expect(screen.getByTestId('check-stats')).not.toHaveTextContent('20%')` fails. |
| PC-22 | v1 | G-22. Count status `maybe` as unverified. Run `m` joins `u`. | The `outcomes` `ShadowUnverified.ShouldBe(1)` receives `2`. |
| PC-23 | v1 | G-23. A reason that contains `unavailable` is not a candidate. `s` and `t` drop. `q` stays out. `shadowRuns` stays 3. | The `reasons` `CandidateRate` `ShouldBe(2.0 / 3.0)` receives `0.0`. That assertion is first on that call. |
| PC-24 | v1 | G-24. When `shadow` is false, set recent `ShadowSelected` to false. Run `a`'s latest row qualifies. | Assertion 10's `a` `ShadowSelected` null check receives `false`. The `d`, `e`, and `g` checks before it pass. |
| PC-25 | v1 | G-25. When `shadowCandidateRuns` is 0, set `ShadowSelectedRate` to `0.0`. `CandidateRate` stays `0.0`. | The `zeroCandidates` `ShadowSelectedRate.ShouldBeNull()` receives `0.0`. |

| PC | Filter |
|---|---|
| PC-1 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-2 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-3 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-4 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-5 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-6 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-7 | `/*/*/ReviewCheckLinksTests/The_containment_read_is_bounded_at_500_rows_and_90_days` |
| PC-8 | `/*/*/ReviewCheckLinksTests/The_containment_read_is_bounded_at_500_rows_and_90_days` |
| PC-9 | `/*/*/ReviewCheckLinksTests/The_containment_read_is_bounded_at_500_rows_and_90_days` |
| PC-10 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-11 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-12 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-13 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-14 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-15 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-16 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-17 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-18 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-19 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-22 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-23 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-24 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |
| PC-25 | `/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run` |

PC-20 and PC-21 are client. They are not in that table: the cell binds a TUnit method. The test title is `a check with no shadow record does not show a zero rate` for PC-20 and `the page shows the definition, source, rates, recent runs, full text and the run context` for PC-21. Binding required after Code writes those titles.

### Out of scope

- Slice B, verifier facts and worth, and any edit under CARD-2415. D-9.
- Editing `Checks.stories.tsx` or `mockData.ts`. D-8. V-17 only checks the shipping page.
- Two collate nodes at the same iteration as the latest select. Each run in this recipe has one matching collate node.
- `ShadowCandidateRuns` and `ShadowSelectedRuns` on the capped call. D-4 names `shadowRuns`, the two rates, and the four outcome counts.
- A literal `take` or window written at one call site while `MaxRows` stays 500 and `WindowDays` stays 90. Assertions 1–4 name both containment calls, `FindingsAsync`, and `stats.WindowDays`, so a green run fails if those sites diverge. The listed mutants change the constants.
- `ReviewCheckStoreTests`. It already applies `since` and `take` on PostgreSQL. This checkpoint does not rebuild that project.
- `GetAsync` for an id `LoadLocal` does not contain. The bound method uses `SEED-0001`, so `FromRunAsync` is not called.
- A shadow check that is absent from the loaded rows because it was not in the catalogue. D-2 rejected dividing by every run in the 90-day scope.
- A page assertion that `0.0` renders `0%`. V-11 and V-12 pin `0.0` on the DTO. The page formats it with the existing `percent` helper, which V-6 already reaches at `20%` and `100%`. PC-20 is the none-versus-zero page guard.
- Session input, parking, migration, a new route, a settings key, and a runner deploy. D-1 and D-6.

### Existing tests affected

`ReviewCheckLinksTests`. The six methods other than `Recent_runs_and_rates_count_selections_and_findings_per_run` stay as they are. The new eighth method is `The_containment_read_is_bounded_at_500_rows_and_90_days`. `ReviewCheckPage.test.tsx`: the path, hover, link, and unknown-check tests stay as they are. The page test gains the shadow assertions. The sixth test is the none case. No migration, no new route, no operation label, no remote script, no statement budget. Public DTO: additive nullable fields on `ReviewCheckStats` and `ReviewCheckRecentRun` (D-6). `tests/impacted-classes.json` names `ReviewCheckParserTests` and does not name this class, the page, or `ReviewCheckDetailService`. No owed Final class from that table.

### Checkpoints

The closed rows are this table. `Min` is the executed count. A failed test counts as executed. There are no `[Arguments]` rows. CP-1 and CP-2 differ in `After`, so each has its own fresh build. A zero-test TRX is not a red witness. CP-1's failed tests are `Recent_runs_and_rates_count_selections_and_findings_per_run` (first assertion `stats.CandidateRate.ShouldBe(2.0 / 6.0)`, actual null) and `The_containment_read_is_bounded_at_500_rows_and_90_days` (one containment call, assertion 2 expects two).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2373-red/` | shadow-stats-red | `/*/*/ReviewCheckLinksTests/*` | V-1 red, V-15 red, R-13 | 8 executed, 6 passed, 2 failed, 0 skipped, exit 1 | 8 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2373/` | shadow-stats-green | `/*/*/ReviewCheckLinksTests/*` | V-1, V-2, V-3, V-4, V-5, V-8, V-9, V-10, V-11, V-12, V-13, V-14, V-15, V-16, V-18, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8, R-9, R-10, R-11, R-13 | 8 executed, 8 passed, 0 failed, 0 skipped, exit 0 | 8 | 14 |
| CP-3 | S1-red | n/a | shadow-page-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/checks src/features/review/checks/ReviewCheckPage.test.tsx` | V-6 red, V-7 red | typecheck and lint passed; 6 tests, 4 passed, 2 failed, exit 1; first failure `expect(screen.getByTestId('check-shadow-stats')).toHaveTextContent('20%')` | n/a | 6 |
| CP-4 | S1 | n/a | shadow-page-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/checks src/features/review/checks/ReviewCheckPage.test.tsx` | V-6, V-7, V-16, V-17, R-1, R-2, R-12, R-13 | `CLIENT TESTS EXIT CODE: 0`; 6 passed, 0 failed | n/a | 6 |

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2373-shadow-check-statistics-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot, including the command rows. Do not wrap those rows in another `build-slot`. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. `bin-c2373-red/` and `bin-c2373/` are the row outputs, each ending in a forward slash. Neither contains the substring `ref`. CP-3 and CP-4 build nothing.

Lane is the default portable Linux-capable placement. The card's platform is Any.

The derived per-row ceiling is `max(15, 3 * EstimatedMinutes)`: 42 minutes for each server row, 18 for each client row. The derived total for the four rows is `max(30, 2 * 40 + 10)` = 90 minutes. Each Code invocation passes one `--after` and runs the two rows in that group. No `totalTimeoutMinutes` and no `totalTimeoutOverrideReason`. Do not add an explicit row timeout. `EstimatedMinutes` 14 and 6 are provisional: there is no measured p95 for this class or this Vitest file on this SHA. Slot wait stays outside those numbers. A row observed over 30 minutes gets a Debug task. Repeat proof: none after green.

### Cost

- Ordinary V/R floor (Code) = 14 + 14 + 6 + 6 = **40 minutes** estimated. `--expect-about` for Code stays 80 minutes (40 plus 40 minutes of authoring). Code does not pay the PC floor.
- PC floor (Mutation) = **668 minutes** estimated, unmeasured. Twenty-three server controls (PC-1 through PC-19 and PC-22 through PC-25), each a red phase and a restored green phase. Each server phase uses the row's 14 minutes because the `Antiphon.Tests` build dominates and no incremental p95 was measured. 23 × 2 × 14 = 644. Two client controls (PC-20, PC-21), each a red phase and a restored green phase at the client row's 6 minutes. 2 × 2 × 6 = 24. 644 + 24 = 668. A mutant loop re-leases per build. The client `-t` filter does not skip typecheck or lint.
- Method scope saves the other six server methods' bodies and does not save the build. Those bodies start zero processes. No measured body p95, so the saving is seconds per phase, not minutes. Zero build-time savings.
- R10. The rates method starts zero git, dotnet, shell, or phone-home processes. Its setup is in-memory JSON and `History` calls. The bound method starts zero processes: seeds come from the embedded resource, `InstanceChecksPath` is null so `LoadInstance` does not walk a directory, and both stores are in-process. The assembly hook may start `TestDbFixture` once per checkpoint process, outside this class. The client row starts node for typecheck, lint, and Vitest. No AppHost and no browser. Assertions are rates, counts, store arguments, and page text. No command text. No seam or budget gap sends this back to Plan.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. The closed control list is the Positive controls table in Verification design. PC-7, PC-8, and PC-9 edit `ReviewCheckDetailService`. The other server controls edit `ReviewCheckDetails.History` or the status rank it uses. PC-20 and PC-21 edit `ReviewCheckPage.tsx`. One control at a time. Restore before the next.

Each server phase is two leases, native `bin/` and `obj/`, no `OutputPath`. The 14 minutes covers both leases. The second lease is not a second build.

`scripts/antiphon build-slot --label pc-build -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false`

`scripts/antiphon build-slot --label pc-run -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false --no-build -- --treenode-filter "/*/*/ReviewCheckLinksTests/Recent_runs_and_rates_count_selections_and_findings_per_run*"`

PC-7, PC-8, and PC-9 use the same two leases with `--treenode-filter "/*/*/ReviewCheckLinksTests/The_containment_read_is_bounded_at_500_rows_and_90_days*"`.

Each client phase is one lease:

`scripts/antiphon build-slot --label pc-page -- scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/checks src/features/review/checks/ReviewCheckPage.test.tsx -t "<the test title>"`

A build failure, a typecheck failure, or zero tests is not a positive-control red. The red is exit 1 on that one method or that one Vitest title, at the assertion named in the table. Restore the source before the green run. Do not batch them.

## Restart and migration

No migration (D-1). No runner deploy. No settings key. No change to posting, gates, or fix verification. The server must restart before `GET /api/review-checks/{id}` returns the new fields, and the built client bundle must be rebuilt before the page shows them. A master land does not restart a host by itself. Verify the running server separately after activation.

## Later

Slice B, verifier facts and worth on shadow findings, belongs on a new Backlog card and not on CARD-2373. `ShadowFinding` has no facts or worth fields (`ReviewReviewSteps.cs:244-248`), and `VerifyAsync` scores `CollateOutput.Candidates` only (`:866`), which is how `7954bfb` keeps a shadow finding out of `ReviewFinding`, posting, and gates. A non-posting shadow verify has to change that path. This plan does not, and that path sits beside the in-flight review methods this dispatch was told not to edit. Request 3's counts are slice A. The worth sentence should move to the new card: score facts and worth onto the shadow finding, store them on the collate JSON, and keep them off `ReviewFinding`, posting, fix verification, and gates. Do not file that card from this task. CARD-2373 stays open until that card exists, so the worth sentence is not dropped when slice A lands.

## Overlap

Read, not edited: `ReviewSelectionSteps.SelectChecksAsync` and `Record` (`ReviewSelectionSteps.cs:114-235`, `830-833`); `ReviewReviewSteps.CollateAsync` shadow split and `ShadowFindingsAsync` (`ReviewReviewSteps.cs:561-566`, `743-755`, `816-855`); `VerifyAsync` (`:864-866`) to confirm it does not see shadow findings. Not read for this slice: `ReviewService.RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewIdentity*`, `ReviewViewer.cs`, `ReviewStateTemplate.cs`.
