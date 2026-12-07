# CARD-2331 — Keep completed verify context scores

One slice for review context ranking quality. The change stays inside the verify scorer and its Unit fixture. It adds no model calls, spend policy, security, migration, public DTO or route, or UI changes. [GitHub #168](https://github.com/michal-ciechan/Antiphon/issues/168)

## Ground truth

Fetched `origin/master` at `43d6a07b34f04af062f64b9c1363f54e3adf555d`. Both slice files match the assigned base `0b4e4e76fd916844d75087175e36e1d7e6b6cdc3`. The board card retains the original oversized-request report. [Investigation](../../investigations/2026-12-07-backlog-vs-master-top-cards.md#reconstructed-scorer-behavior)

| Card premise | Current code |
| --- | --- |
| An oversized request should split and keep prior scores. | `31138558a5ef2d2ef079cf7cf221f80cde03aabf` landed provider token budgeting and recursive `TooLarge` bisection. An oversized singleton stays unscored and processing continues. `A_token_oversized_batch_is_halved_until_it_fits_and_every_score_is_kept` and `A_unit_too_large_even_alone_stays_unscored_and_every_other_score_is_kept` cover those paths. |
| An unreadable answer in a later batch should leave earlier scores usable. | `ReviewVerifyUnits.ScoreAsync` at lines 248–254 and 283–294 writes scores as it reads the answer and then returns a null map on any missing, refused, or unreadable score. `BuildAsync` at lines 145–154 abandons that model scorer and advances to the next configured scorer. The existing incomplete-answer test covers one batch. |
| A truncated whole response should report the failed batch too. | `JevSystemOneClient` classifies malformed JSON as `SchemaFailure`. If the `DecisionChain` exhausts its entries it throws a `DecisionChainException` with `schema-failure` in its call outcomes. `ScoreAsync` already keeps earlier scores for this exception path, but the diagnostic has no batch index and an earlier size reason can mask it. |
| The ranking and diagnostic can use the existing context selection. | `ReviewVerifyUnits.Rank` consumes a partial score map and orders its unscored tail. `BuildAsync` sets `ReviewFindingContext.Fallback` and `UnscoredUnits`. `ReviewReviewSteps.ContextScoring` projects the existing summary and `ReviewTraceMapper` exports `antiphon.context.fallbacks`. |

## Decisions

- **D-1. Commit scores per readable scoring request.** In `ScoreAsync.AskAsync`, stage `(pool unit, score)` values locally and merge them into the existing `scores` map only after every question in that answer passes the current read checks. On a terminal unreadable answer, stop the scorer's batch loop. Keep the map when any earlier request committed scores. With an empty map, take the existing next-scorer or unranked diff fallback. Keeping the readable prefix of the failing answer would let an incomplete first batch bypass the existing fallback. Discarding the map loses completed work.
- **D-2. Keep the scorer and let `Rank` merge the ranking.** The original anchor stays pinned first. For other units, `Rank` sorts scored units by their exact stored model scores, descending, then sorts missing units by its existing heuristic, descending, and marks them `Unscored`. Each group breaks ties by ordinal path and start offset. The anchor also receives the existing score and marker for its group. Keep the existing context budget. Failed and later unasked units use that tail rule, so a second scorer pass or model retry would change the existing ranking and call path.
- **D-3. Number requests in scoring order and reuse the fallback field.** Count 1-based `AskAsync` invocations for each scorer and finding, including a split parent and each child request in left-to-right order. A child that returned a complete answer commits independently. The chain's internal provider attempts share the request index. Emit `batch 2: no readable score for unit_3` for the example in V-1, under the existing scorer and `left 2 of 4 units unscored (ranked last, by the heuristic)` text. For a terminal schema exception, recognize `SchemaFailure` or the chain's `schema-failure` call outcome and use `batch N: unreadable decision response (schema failure)`. Give the stopping reason priority over any earlier size note and retain the size note if present. Use the existing `Fallback`, summary and trace projection. Preserve usage accumulation, ordinary request-error handling, `TooLarge` splitting and singleton behavior, and caller cancellation. A separate field would duplicate the existing diagnostic channel.

## Slices

| Slice | Source | Direct test |
| --- | --- | --- |
| S1 | `server/Application/Review/ReviewVerifyUnits.cs` — update `ScoreAsync` and its private outcome comment. `BuildAsync` and `Rank` already accept partial maps. | `tests/Antiphon.Tests/Review/ReviewVerifyUnitsTests.cs` — add the single V-1 witness and reuse the named regressions. |
| S3 | Share answer-name validation between CLI, chat and Jev, check native score index spelling in Jev, and preserve the terminal reason in `ScoreAsync`. | V-2 to V-4 and R-4 to R-5 through the real adapters and decision chain. |

**Existing tests affected.** CP-1 covers the direct scorer tests named below. The test file matches the `test-lane-category` and `test-fixture-cleanup` rows. The derived index maps `ReviewVerifyUnits.cs` to `ReviewTraceExportTests`. Those wider checks belong to rc. No migration, public DTO or route, operation label, remote script function, or statement-budget change. [Impacted classes (CARD-1782)](../../testing-and-build.md#impacted-classes-card-1782)

## Performance budget

Portable server review Unit lane. `Antiphon.Tests` directly references `Antiphon.Server`; the checkpoint builds its existing project-reference closure once per pin and runs only the named methods. Record the evaluated graph in build evidence. The test host starts once per row. Each test owns and disposes its in-memory `VerifyWorld` with scripted decision and completion calls or an in-process HTTP handler. Container start/readiness, web host, migrations, database seed/restore/clone, and real HTTP, database or child-process calls from the tests are inapplicable. Allow about 9 minutes for restore/build, up to 30 seconds for discovery and fixture prep, approximately 2 seconds per method case for body and disposal, and about 30 seconds for teardown and receipts. Estimate 10 minutes per row and 20 minutes total for the two pins, before slot admission. The full Code estimate is 40–70 minutes including authoring. [Performance standards](../../testing-and-build.md#performance-standards)

The comparable build proxy is the 2026-11-30 Linux checkpoint census (report `9147a1fefb6ef28d1a1139a5284a12a919b21b13`, mixed loads, `Antiphon.Tests` build n=105, p50 507 s and p90 784 s). Small rows had median 12 s startup and 9 s execution. Exact-selection p95 is unknown. Use `--row-timeout 26m` for both pins, provisionally about twice the build p90 proxy, and retain the green run's derived 30-minute execution allowance. Record slot wait separately under the tool's bounded acquisition (45 minutes by default). Add no per-test timeout. Under CARD-2331/CARD-1404 retain ordinary red/green timings and up to the next three comparable rc samples when the selection runs, with no timing-only reruns. With enough comparable samples use about 2× the measured p95 by phase and lane. A selection expected or observed beyond 30 minutes goes to Debug with its timing and source identity. [Timing census](../../investigations/2026-11-30-dev-loop-speed.md#1-time-breakdown-last-50-completed-tasks-per-role-project-d4ea7ae9)

Retain ignored checkpoint receipts, fresh TRX per pin, build and slot times, exact method membership, SHA, host/platform and load under `.antiphon/c2331-checkpoints/`. Record startup, prep, test-body and teardown times where exposed, unknown phases and any unattributed remainder. Fake calls complete in process, with no new external deadline or phase instrumentation.

## Verification design

**V-1** `Verify_keeps_completed_scores_when_a_later_batch_answer_is_unreadable`. Use `VerifyWorld` with `ScriptedDecisions`, decision-model then heuristic, and four equal-length one-line paragraphs separated by blank lines in the changed `extraPath` `Pool.txt`. Make line 7 the finding anchor, keep the default changed `.cs` files unseeded, and size `MaxQuestionChars` for two questions per request. Give verify enough context budget to select all four. Script `unit_0`, `unit_1` and `unit_2` with yes probabilities 0.10, 0.90 and 0.98. Omit `unit_3` to simulate a truncated answer. Assert that the two requests asked `[unit_0, unit_1]` and `[unit_2, unit_3]` before evaluating the result. Master then fails the `Scorer` assertion because it returns `heuristic`. Green asserts `decision-model:context-relevance`, then checks `Unscored` by start line for line 5 and line 7 and expects `UnscoredUnits` equal to 2. Assert exact stored scores 900 and 100 on lines 3 and 1 and the selected start-line order `[7, 3, 1, 5]`. Assert the batch index and reason in `Fallback`, summary and `antiphon.context.fallbacks` using the existing verify trace fixture pattern.

| Regression | Existing test and proof |
| --- | --- |
| R-1 Oversized requests | `A_token_oversized_batch_is_halved_until_it_fits_and_every_score_is_kept` proves split requests recover every score. `A_unit_too_large_even_alone_stays_unscored_and_every_other_score_is_kept` proves the singleton fallback and size diagnostic. |
| R-2 All answers readable | `Batches_are_budgeted_under_the_providers_max_input_tokens` proves multiple accepted batches rank by the model with no unscored units. The complete case of `Verify_uses_the_first_scorer_with_complete_answers` checks the exact model score and pinned anchor. |
| R-3 First answer incomplete | The two incomplete cases of `Verify_uses_the_first_scorer_with_complete_answers` prove heuristic fallback and the unranked diff path when no request completed. |

Positive controls are for a separately commissioned SourceLanding Mutation only.

| PC | Mutation site and change | Detecting filter | Expected red |
| --- | --- | --- | --- |
| PC-1 | In `ScoreAsync`, drop the completed score map on the unreadable-answer exit. | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Verify_keeps_completed_scores_when_a_later_batch_answer_is_unreadable` | `Scorer` returns `heuristic` instead of `decision-model:context-relevance`. |
| PC-2 | In `AskAsync`, copy each readable answer into the global map before validating the rest of its request. | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Verify_keeps_completed_scores_when_a_later_batch_answer_is_unreadable` | The marker assertion for the unit on line 5 fails because that prefix score leaked from the failed batch. |

Commit and push V-1 alone. Run the single exact V-1 filter shown above as the red-first `CP-RED` row via `scripts/antiphon checkpoints row --name CP-RED`, with `--project tests/Antiphon.Tests --output-path bin-c2331-red/ --min-executed 1 --results-root .antiphon/c2331-checkpoints/red --row-timeout 26m` and `--expected-source-sha` set to committed HEAD. Require one executed failure at the scorer assertion. Commit and push the fix before CP-1. Run `scripts/antiphon checkpoints run --plan <this-plan> --after S1 --row-timeout 26m --results-root .antiphon/c2331-checkpoints/green` with `--expected-source-sha` set to fixed HEAD. Wait for the terminal receipt and check exactly seven executed cases, with zero failures and skips. The four existing method prefixes had no suffix collisions at the master pin, and the new prefix was absent. Wider guards and source mutations are outside Code verification.

## Round 3 repair

Review `af204423` verified 137 direct cases at `db9e02ae0de63329d1d959a80286629852c54066` and found three gaps. The invariant is that only unambiguous, readable responses can commit batch scores, and the diagnostic names why scoring stopped. All affected classes are bounded. Reuse the 26-minute row timeout and budget one build of `Antiphon.Tests` per source pin plus one smaller `Antiphon.Tests.Invariants` build at the fixed pin. The direct green row includes the seven CP-1 cases. Use the standalone checkpoint tool for this round because the serving API lacks the current-assignment route for the plan launcher.

| ID | Input class and observable result |
| --- | --- |
| V-2 | Answer names compare by Unicode NFKC, trim and ordinal case-insensitive equality. Array names and map keys share that rule. A lone matching name maps back to the original question ID. Distinct unknown names are ignored. Two equal names after normalization are a schema failure before payload mapping, including raw duplicates, case or whitespace variants, compatibility aliases and combinations, either order, equal or conflicting scores, and null or unreadable payloads. Keep completed batches on a later duplicate and fall back on a first-batch duplicate. |
| V-3 | Native probability keys must be the invariant decimal spelling of an in-range nonnegative index. Reject leading zeros, signs, whitespace, fractions and exponents, non-ASCII digits, embedded control characters, empty or unparseable keys, integer overflow, out-of-range values, and duplicate entries. The five-level fixture proves the valid top score and rejects a lone `04` in both mean and mode. |
| V-4 | The terminal stopping reason comes first in selection, summary and trace, followed by the earlier oversized-unit note. Exercise chain exhaustion after schema failure with a timeout, unavailable, rate-limited, not-configured or schema-failed secondary entry, and immediate rejection. |
| R-4 | Preserve sparse mean/mode weighting, scalar fallback for an empty distribution, the legacy label path, and the existing 500/750 witness. |
| R-5 | Preserve size budget skipping, provider `TooLarge` bisection and singleton continuation, partial-batch atomicity, first-provider rejection and caller cancellation. |

Commit and push the wire witnesses before the production repair. Run CP-R3-RED on that pin with a method filter covering the five new verify methods and the extended `System_one_rejects_invalid_native_score_distributions` table. Inspect the fresh TRX for assertion failures caused by each defect. Then run the fixed-pin checkpoint rows. PC-1 and PC-2 stay pending for SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2331-green/` | portable-review-scorer | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/(Verify_keeps_completed_scores_when_a_later_batch_answer_is_unreadable*)\|(A_token_oversized_batch_is_halved_until_it_fits_and_every_score_is_kept*)\|(A_unit_too_large_even_alone_stays_unscored_and_every_other_score_is_kept*)\|(Batches_are_budgeted_under_the_providers_max_input_tokens*)\|(Verify_uses_the_first_scorer_with_complete_answers*)` | V-1, R-1, R-2, R-3 | all 7 cases, 0 failed/skipped | 7 | 10 |
| CP-2 | S3 | `tests/Antiphon.Tests -> bin-c2331-r3-green/` | portable-review-scorer | `/*/Antiphon.Tests.Review/(ReviewVerifyUnitsTests*)\|(ClaudeCliTransportTests*)\|(DecisionChainTests*)/*` | V-1, V-2, V-3, V-4, R-1, R-2, R-3, R-4, R-5 | direct cases, 0 failed/skipped | 138 | 15 |
| CP-3 | S3 | `CP-2` | test-lane-category | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | Unit/Integration classification on test edits | 2 passed | 2 | 1 |
| CP-4 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c2331-invariants/` | test-fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | fixture cleanup custody on test edits | 1 passed | 1 | 3 |
