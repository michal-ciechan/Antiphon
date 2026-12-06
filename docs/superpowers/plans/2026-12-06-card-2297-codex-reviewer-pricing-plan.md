# CARD-2297 - Price one-shot Codex reviewers

Base `acc6d847bc9fb795b4782db5bb3e72252ea043e4`. The card and GitHub #152 both report Codex reviewer calls recorded at $0. This slice covers direct one-shot Codex reviewers with an explicitly configured model rate. An unpriced call still delivers its answer and records zero USD with an explicit basis. [GitHub #152](https://github.com/michal-ciechan/Antiphon/issues/152)

## Ground truth

| Card assumption | Behavior at the base SHA |
|---|---|
| The Codex CLI exposes the three counters. | The captured JSONL fixture has `input_tokens=17343`, `cached_input_tokens=14208`, and `output_tokens=6`. `CodexCliAdapter.Parse` takes the last `turn.completed` usage object, returns input and output, drops cached input, and returns `0m`. It uses the requested model or reports `unknown` if the CLI chose its default. [Captured shape](../../../tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs#L22) [Adapter](../../../server/Infrastructure/Review/CliProfileAdapters.cs#L125) |
| Each completion event is an independent bill. | Codex 0.172.0 builds `turn.completed.usage` from its last thread-total snapshot and shuts down after the completed turn. The reviewer launches a fresh `codex exec` per attempt, so the snapshot is the total for that invocation, including internal model calls. The repo's A2A reader also takes a terminal snapshot, but the reviewer does not use its resume path. [Pinned upstream processor](https://github.com/openai/codex/blob/rust-v0.172.0/codex-rs/exec/src/event_processor_with_jsonl_output.rs#L492-L519) [Snapshot fields](https://github.com/openai/codex/blob/rust-v0.172.0/codex-rs/exec/src/event_processor_with_jsonl_output.rs#L110-L120) [Reviewer command](../../../server/Infrastructure/Review/CliProfileAdapters.cs#L129) |
| An existing exact-model rates table can price the reviewer. | Delegation uses `Delegation:Pricing:KindRates:<AgentKind>:<AgentModelLevel>` with fallback to `Rates:<AgentModelLevel>`, via `DelegationCost`. Its fields are `InputPerMillion`, `OutputPerMillion`, `CacheReadPerMillion` and `CacheWritePerMillion`. The only shipped kind overlay is Grok. A Codex miss can fall through to Claude-tier prices. Review HTTP providers use their own input/output per-million settings on `Review:Decisions:Providers:<id>` and `Review:Completions:Providers:<id>`. The one-shot reviewer settings have profile models by tier and no rates table. [Delegation settings](../../../server/Application/Settings/DelegationPricingSettings.cs) [Tier lookup](../../../server/Application/Services/DelegationCost.cs) [Review provider settings](../../../server/Application/Settings/ReviewDecisionSettings.cs) [CLI profile settings](../../../server/Application/Settings/ReviewAgentSettings.cs#L340) |
| Existing cost and basis fields are enough. | The runner builds `ReviewAgentUsage` with the Claude price multiplier and cost-basis resolution for all admitted profiles. Claude parses `total_cost_usd` and classifies it by its existing config/environment precedence. `FanOutAsync` adds each prior answer's usage to the reviewer child, including completed CLI answers rejected as invalid ABF before retry. Child and model-cache rows store cost and basis. Public review summaries and publish-time usage sum child rows, while the persisted `ReviewRun.CostUsd` is incremented by the executor only for returned node usage. Fan-out does not return its child usage, so the persisted run counter misses reviewer spend. [Runner](../../../server/Application/Review/CliReviewAgentRunner.cs#L190) [Fan-out](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L187) [Executor](../../../server/Application/Review/ReviewWorkflowExecutor.cs#L413) [EF mapping](../../../server/Infrastructure/Data/ReviewEngineModel.cs#L130) |
| The CARD-2298 verifier work supplies reusable pricing. | The comparison branch `feat/card-task-985613e3` at `e95436d63219124c3f5abcb7f1b0e5e2cfd89ea1` changes Verify fallback only. It uses the existing `CompletionChain` call ledger, which sums attempt costs and keeps each attempt's basis, then sends node usage through the existing executor. Direct CLI reviewers bypass that chain. No dependency on that branch. [Completion ledger at base](../../../server/Application/Review/Decisions/CompletionChain.cs) [Verify path at base](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L594) |

## Decisions

- **D-1. Bind an opt-in table to the existing typed CLI profile settings.** Use `Review:Agents:Cli:Profiles:codex:Prices:<model-id>:{InputPerMillionUsd,CachedInputPerMillionUsd,OutputPerMillionUsd}`, three decimal USD rates per 1,000,000 tokens. Use nullable fields to distinguish a complete row with intentional zero prices from a missing or partial row. The table ships empty. An incomplete, negative or arithmetically unusable row leaves that call unpriced with a structured pricing diagnostic. Standard typed binding still governs values that cannot be parsed as decimals. Document the equivalent environment key, for example `Review__Agents__Cli__Profiles__codex__Prices__gpt-6.2-sol__InputPerMillionUsd`. Reuse the existing `ReviewAgentSettings` bind. A new review-wide provider registry or live price service would expand the slice. Delegation's tier fallbacks and Claude's price multiplier can silently substitute a different price.
- **D-2. Look up the model actually selected for the CLI request.** Use the trimmed, explicit `-m` model ID and an exact case-insensitive key match. Keep existing run/group/repo/profile and tier resolution. The Codex delegation level table lists `gpt-6.2-astra`, `gpt-6.2-sol` and `gpt-5.6-luna`. These are examples of keys if selected by the reviewer, and High and Medium can share the same model key. A custom explicit ID can have its own row. An absent model, an `unknown` result, or a lookup miss is unpriced. Guessing the CLI default, using a tier name as a price key, or choosing a rate from a similar alias could misstate spend. [Codex model level table](../../agent-kinds.md#3-model-levels)
- **D-3. Price the final snapshot once at microdollar precision.** Carry nullable, strictly parsed Int64 pricing counters across the existing `ClaudeCliResult` seam, using an additive Codex usage member so existing positional callers still compile. The adapter captures usage and the reviewer runner prices it from its options. For total input `I`, cached input `C`, and output `O`, compute `((I - C) * inputRate + C * cachedRate + O * outputRate) / 1_000_000m`. Cached input is already included in total input. Use just these three counters, with no extra reasoning or cache-write charge. Align the exact decimal rate coefficients before multiplication and addition, then round the resulting microdollar amount once, midpoint away from zero, matching the existing delegation rounding and the review stores' `numeric(18,6)` scale. Sum those receipt amounts as decimals. Independent bucket rounding or floating point would let the node, run and cache diverge. Use arithmetic and storage range checks so infeasible pricing data leaves a successful answer unpriced.
- **D-4. Refuse a price for suspect usage and keep the answer.** Require all three counters to be present, integer and nonnegative, with `C <= I`. For absent, partial, negative, fractional, out-of-range or inconsistent usage, record zero USD with `unpriced`. Preserve valid reported input/output counts and default an invalid or absent display counter to zero. All three explicit zeros are also `unpriced`, because the pinned CLI emits a default zero snapshot when it never received usage. A complete nonzero snapshot may price to zero through configured rates or micro-dollar rounding and still carries the priced basis. Clamping invalid counters would manufacture a plausible bill from inconsistent inputs.
- **D-5. Use the existing estimate basis and add an explicit missing-price basis.** Record `api-equivalent` for a configured Codex estimate and `unpriced` for a call covered by D-2 or D-4. Continue to use `actual` where existing providers report or identify metered spend. Current summary projections recognize exactly `api-equivalent` and put other positive amounts in actual spend, so a new positive `configured` basis would require wider consumer changes. A structured completion diagnostic carries the effective model, final cost, basis and reason for an unpriced call, without prompt or output contents. The persisted child basis and existing trace attribute are the durable signal for an entirely unpriced reviewer. The configured table is an estimate at the requested ID, with no invoice or served-model guarantee. [Cost split](../../../server/Application/Review/Execution/ReviewRunUsage.cs#L416) [Trace basis](../../../server/Application/Review/ReviewTraceExport.cs#L475)
- **D-6. Count each newly accepted CLI completion once at the fan-out boundary.** The adapter uses the last completion snapshot, including when a preceding snapshot appears. The runner's pending polls carry no usage and replaying a finished handle only returns the same receipt. Use the existing fan-out lifecycle as the sole consumer, with one contribution per newly consumed completion including a completed, malformed ABF answer that leads to a fresh attempt. Thread the same newly accepted Codex amount into the persisted run counter under the existing reviewer save transaction and iteration lock. Derive the delta only from the current completed direct `codex` CLI attempt, identified by its transport and CLI profile provenance, never from a child cumulative total, chain attempt, cache savings or output trace. Confirm the stored child still represents the same pending attempt and handle, and apply any delta to the current persisted run counter under that lock. Persist the child state and run delta together, with completed and superseded child replays contributing nothing. Keep the fan-out parent usage empty so node-sum readers and the executor cannot add the child again. A hit on the model-call cache has zero spend and its recorded historical basis/savings. A retry with one unpriced answer retains `api-equivalent` if it has positive priced spend, and the call diagnostic records the unpriced attempt. If the total is zero, use `unpriced` when any consumed answer was unpriced. This keeps the stored positive charges classified as estimates under the existing one-basis-per-child shape. [Reviewer save guard](../../../server/Application/Review/Execution/ReviewWalk.cs#L164) [Cache hit accounting](../../../server/Application/Review/Cache/ReviewModelCache.cs#L414)

## Budget and availability

| Consumer | Effect of turning on a rate |
|---|---|
| `ReviewEvals.Score` checks `expect.maxCostUsd` against `ReviewEvalRunState.CostUsd`, projected from the stored run by `ReviewEvalArtifactReplay`. | A completed priced eval can now fail an existing expectation it passed at $0. This is a score after execution. It does not stop a reviewer or block live PR admission. [Scoring](../../../server/Application/Review/ReviewEvals.cs#L323) [Projection](../../../server/Application/Review/ReviewEvalArtifactReplay.cs#L27) |
| `AgentTaskService` and `AgentTaskDispatcher` check `Delegation:MaxCostUsdPerRoot` on delegation task subtrees. | Those ceilings read AgentTask spend. The direct CLI runner does not create AgentTask rows for these calls. [Creation gate](../../../server/Application/Services/AgentTaskService.cs#L776) [Dispatch gate](../../../server/Application/Services/AgentTaskDispatcher.cs#L8080) |
| Review trigger `MaxRunsPerDay`, reviewer slots and timeout, and any reviewer pack token limits. | Admission reads run counts, capacity, time or tokens. The priced USD field is absent from these decisions. [Trigger budget](../../../server/Application/Review/ReviewTriggerBudgets.cs) [CLI settings](../../../server/Application/Settings/ReviewAgentSettings.cs#L237) |
| `ReviewService.CostsAsync`, publish-time `ReviewRunUsage`, `ReviewStore` metrics and the trace exporter. | Display, metrics, and telemetry see the added estimates. The node-based reports consume child cost once. The stored run-based metrics and trace root consume the run counter. Existing cache hits may show recorded savings for a priced fill and still spend zero. [Review lists](../../../server/Application/Review/ReviewService.cs#L2374) [Publish summary](../../../server/Application/Review/Execution/ReviewRunUsage.cs) [Store metrics](../../../server/Infrastructure/Data/ReviewStore.cs#L165) [Trace export](../../../server/Application/Review/ReviewTraceExport.cs#L240) |

The integrity risk is a wrong model rate, a double-charged cached prefix, or a duplicate attempt delta. Confirm the effective model IDs and all three configured rates before activation. The evaluation threshold is the dollar comparison found on this path. Check configured dry-run expectations and compare the first authorized configured run's child basis/cost, run total and trace. Use a fresh completed invocation or a controlled cache bypass for that check so a historical cached zero does not hide activation. Check that a no-rate call records `unpriced`.

**Restart designation on activation** is **SERVER** for the code and options. Schedule through the normal qualified server rollout. The CLI runner keeps handles in memory, so arrange the activation around active direct reviewers using the existing restart procedure for those runs. No new input-waiting session is introduced.

## Slices

| Slice | Files and implementation | Direct tests |
|---|---|---|
| S1 pricing and ledger | `server/Application/Settings/ReviewAgentSettings.cs` for the typed profile table. `server/Application/Interfaces/IClaudeCli.cs` and `server/Infrastructure/Review/CliProfileAdapters.cs` for the raw Codex counters. `server/Application/Review/CliReviewAgentRunner.cs` for lookups, pricing and basis. `server/Application/Review/Execution/ReviewReviewSteps.cs` and `server/Application/Review/Execution/ReviewWalk.cs` for guarded child and run accounting. Update the Codex profile note in `docs/features/012-review-engine/getting-started.md` with the opt-in keys and basis. | Extend `tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs` for the parser/runner. Add `tests/Antiphon.Tests/Review/C2297CodexReviewerLedgerTests.cs` for the persisted fan-out. Commit and push the tests first, prove the one baseline witness, then commit and push the fix and run CP-1. |

**Existing tests affected.** In `ReviewCliProfileTests`, change the old no-rate expectation from `actual` to `unpriced`, keeping the profile, request model, tools, CLI name/version and zero cost assertions. Update the captured adapter-result expectation when adding the new usage member. Preserve CLI admission, authentication/exit behavior, and Claude/decision contracts. The server file paths select no explicit CARD-1782 row. The test edits select `test-lane-category` and `test-fixture-cleanup`. The derived lookup also reaches CLI process/transport, cache, workflow, cost summary, and trace consumers. Those selections and the C2082 and plan-selection guards belong to rc qualification. There is no migration, DTO/route shape, timing operation label, remote script function, or statement-budget edit. [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) [Impacted-classes table](../../../tests/impacted-classes.json)

## Tests to write first

Bind the configuration through in-memory keys and use a scripted `IClaudeCli` that passes real JSONL through the Codex adapter. This reaches the current product code on the predecessor without requiring a new production property to compile the tests. Give tests a real requested model and use the same fake result stamping as `ClaudeCliProcess`. Set the existing Claude cost-basis option to `actual` for deterministic predecessor behavior. Keep each row below independently assertable.

| Witness | Input and expected behavior | Predicted red at the base |
|---|---|---|
| V-1 `Configured_codex_reviewer_records_exact_estimated_cost` | At rates $2.50/$0.40/$10.00, use `2000/0/100` for total input/cached/output. Expect `0.006000m`, `api-equivalent`, original input/output counts and model. A Claude price multiplier in the same settings cannot affect this result. | Cost is `0m` and basis is `actual`. |
| V-2 `Codex_prices_the_cached_subset_and_final_snapshot_once` | Use `17343/14208/6` at the same rates with a smaller synthetic cumulative snapshot before the final snapshot. Expect `0.013581m` after rounding `0.0135807m`, total input 17343 and the final message. | The runner returns zero cost. |
| V-3 `Unmatched_codex_model_records_unpriced_zero` | Use nonzero usage with an unknown explicit ID in one case and no requested ID in the other, with a different model's rate available in both. Both complete with zero, `unpriced`, and the available input/output. | The basis is `actual`. |
| V-4 `Unusable_codex_usage_records_unpriced_zero` | At a matched model, cover cached greater than total, negative input, negative cached, negative output, fractional cached, absent cached key, missing usage object, and explicit all-zero counters as eight cases. Check zero, `unpriced`, the successful answer and the nonnegative display counters. | The basis is `actual` and invalid displayed counts can leak through. |
| V-5 `Codex_reviewer_retry_counts_each_completed_invocation_once` | Drive the real `FanOutAsync` against the shared Postgres fixture using a scoped cloned database and the real CLI runner with scripted JSONL. Use one group, a valid context pack, a first invalid ABF answer with V-2's final usages, and a second valid answer with `1200/200/60` at the same rates. Observe pending polls and poll again after settlement under a fresh persisted read. Expect two CLI invocations, 18543 input, 66 output, child estimate `0.016761m`, and stored run delta `0.016761m`, with no fan-out-parent cost. Preseed an unrelated run cost and require its preservation. Check the existing eval cost projection fails a threshold just below the final total. | The child and run delta remain zero. This is the one pre-fix run. |

Use the runner's `Completion(handle)` with a bounded wait to advance each poll deterministically. Reuse the existing Review scripted host and database seams to exercise persistence. TestDesign owns the final case roster, measured deadlines and baseline evidence.

### Checkpoints

CP-1 is the closed green Code manifest. The lane is portable server Review (Unit plus one Postgres integration witness). Both live runner discovery reads returned HTTP 200 and the default eligible runner is Linux. The tests have no OS requirement. Recheck the runner reads at dispatch and omit both `--runner` and `--platform`. Class filters are namespace-qualified. The source census found one `ReviewCliProfileTests` and no class sharing either operand prefix. Recheck on the witness commit and require fresh TRX names and exact counts because the wildcard is intentional. [Combined filters](../../testing-and-build.md#combined-class-filters-card-0403)

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2297-review-green/` | portable-review-accounting | `/*/Antiphon.Tests.Review/(ReviewCliProfileTests*)\|(C2297CodexReviewerLedgerTests*)/*` | V-1 through V-12, V-14 through V-17, V-19 and their R rows | 52 passed, 0 failed/skipped (41 profile results and 11 ledger results) | 52 | 30 |

totalTimeoutMinutes: 70

Use the single-row launcher when the plan launcher refuses the assignment with HTTP 422. TestDesign ran the first command on the pushed test-only commit and recorded the decisive predecessor failures below. Code runs CP-1 on the pushed fix commit with a fresh isolated output. Keep the original checkpoint line and matching TRX with the exact class counts. Exit 4 reports the row as unrun. The independent slot wait is 10 minutes. The leased row deadline is 30 minutes, about twice the single comparable wall observation. When using the plan launcher, pass the explicit `--row-timeout 30m` to match the single-row deadline.

```sh
scripts/antiphon checkpoints row --name CP-1-base --project tests/Antiphon.Tests \
  --output-path bin-c2297-review-base-proof/ \
  --filter '/*/Antiphon.Tests.Review/(ReviewCliProfileTests*)|(C2297CodexReviewerLedgerTests*)/*' \
  --min-executed 41 --expect ReviewCliProfileTests,C2297CodexReviewerLedgerTests.Codex_reviewer_retry_counts_each_completed_invocation_once \
  --slot-wait-minutes 10 --row-timeout 26m --results-root .antiphon/checkpoints/c2297-base-proof \
  --expected-source-sha "$(git rev-parse HEAD)"

scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests \
  --output-path bin-c2297-review-green/ \
  --filter '/*/Antiphon.Tests.Review/(ReviewCliProfileTests*)|(C2297CodexReviewerLedgerTests*)/*' \
  --min-executed 52 --expect ReviewCliProfileTests,C2297CodexReviewerLedgerTests \
  --slot-wait-minutes 10 --row-timeout 30m --results-root .antiphon/checkpoints/c2297-green \
  --expected-source-sha "$(git rev-parse HEAD)"
```

### RC qualification guard rows

These are the requested repository guard rows on the rc lane. The later testing policy limits ordinary Code and Review to the direct changed tests. Counts are source-based and phase estimates are provisional with the qualification builds already available. The plan-selection class includes its C2082 reader-ownership assertions, and the historical selection class exercises the C2082 expanded cases.

| Guard | Lane and project | Exact filter | Expected | Test-phase estimate |
|---|---|---|---|---:|
| Test lane | RC repository invariant, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | 2 pass, 0 fail/skip | 30 s |
| Fixture cleanup | RC server-free invariant, `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | 1 pass, 0 fail/skip | 45 s |
| CARD-2082 case selection | RC repository invariant, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/HistoricalCheckpointCaseSelectionTests/*` | 1 pass, 0 fail/skip | 30 s |
| Plan class selection and C2082 reader ownership | RC repository invariant, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | 6 pass, 0 fail/skip | 2 min |

## Performance budget

Antiphon.Tests already references Antiphon.Server and its test support, runner and checkpoint dependencies. The slice introduces no project edges. The one selected Review Unit class exercises pricing through the runner and the one integration method exercises the child/run commit boundary. Portable code and its dependent server features get wider coverage through rc. [Performance standards](../../testing-and-build.md#performance-standards)

| Phase | Provisional estimate and evidence |
|---|---|
| Admission and compile | Record lease wait separately. The historical Linux proxy has median 45 s, p90 421 s wait, and median 507 s, p90 784 s for 105 Antiphon.Tests builds under mixed load at varying November source pins. Estimate about 9 min build and 2 min checkpoint overhead per cold row. Keep the finite 10 min slot wait distinct from the 26 min leased row deadline. |
| Container and data | Budget up to 60 s for the shared test container start/readiness, 30 s for template data prep and migrations, and 5 s for the single test database clone, overlapping setup only as the existing fixture permits. Reuse the assembly-owned `TestDbFixture` and migrated template once per row. Isolate V-5 with its own clone and drop it during teardown. The Unit cases use in-memory inputs and a per-case temporary directory. No fresh web host, AppHost, production runner, or live provider is needed. |
| Host, test body and teardown | Prior small Review selection host startup/test wall/teardown was 8.57/1.50/0.82 s. Budget 15 s test-host startup, up to 3 s per Unit result including scratch I/O, up to 15 s for the integration body including DB round trips and deterministic completion, and 15 s for clone/container disposal and TRX finalization. The runner's fixture completion wait is bounded provisionally at 6 s, derived from twice the 3 s provisional case budget. Keep cancellation on database and runner operations. |
| Batch and row deadline | The plan-stage proxy estimated 13 minutes per row. The adjacent Linux Review precedent measured 725.18 s row wall and 1.27 s per-result p95 at `5e75db73b8f4c97634c639a595487658a0df1cd8` (24 cores, load 18.92/27.98/28.75, SDK 10.0.404, 66 results, no DB). Its parity row measured 626.52 s. TestDesign measured one comparable CARD-2297 row at 890.57 s wall, including the DB fixture. Use about 15 min for expected work, a 30 min leased deadline and conservative table budget, and the separate 10 min admission cap. A single observation establishes no row p95. See Cost below. |

Retain the first authorized red and green receipts and take up to five comparable observations across authorized CARD-2297 and scheduled qualification runs. Use the measured case and row p95s when the sample is adequate and use deadlines near 2x those figures. Until then identify the sample and provisional assumption on CARD-2297. Capture per-result durations, exact groups/categories, source SHA, host/platform, load and run ID in ignored `.antiphon/checkpoints/c2297-*/` receipts, TRX and phase timing. Record build and slot wait separately, DB readiness, migration, clone and teardown phases, and DB, filesystem, process and fake-provider time by call kind. Record unavailable phases as unknown and the unattributed remainder separately from wall time. Use existing timing hooks. For any selection or run expected or observed over 30 minutes, commission Debug with the exact selection, timings, load, source and run identity. [Linux timing census](../../investigations/2026-11-30-dev-loop-speed.md) [Phase timing](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514)

## Scope and operator decisions

- Outside this slice are Claude gateway pricing from the other part of #152, Codex delegates and resumed sessions, Codex decision/completion-chain pricing, live rate discovery, cache invalidation or repricing, historical backfill, and new billing or spend-admission gates. Existing cache hits and historical rows retain their stored basis and amounts.
- The operator owns the authoritative rate source, the first model IDs and three USD rates to seed, and the server activation window. The plan assumes an empty default table and test-only example prices. Before enabling a row, decide whether any configured eval spend expectation should be revised after observing the new estimate. Those decisions can follow TestDesign and require no production-rate assumption for the implementation.

## Verification design

### Inspection

| Bodies read | Boundary and evidence |
|---|---|
| `CodexCliAdapter.Parse`, `ClaudeCliProcess.RunAsync`, `ReviewAgentSettings.CliModelFor`, `CliReviewAgentRunner.RunAsync/Poll/ExecuteAsync`, `ClaudeCliCostBasis` | V-1 through V-4, V-6, V-7 and V-9 use configured options, production event names and the real adapter/runner. The CLI invocation and binary version discovery are scripted. |
| `ReviewReviewSteps.FanOutAsync/Usage`, `ReviewWalk.SaveReviewerIfCurrentAsync`, `ReviewWorkflowExecutor` usage handling, `ReviewModelCache` hit usage, `ReviewEngineModel` cost mapping | V-5 exercises actual child/run persistence and R-5, R-6 and R-7 cover duplicate or stale writes at that boundary. Cache and chain provenance have separately specified controls below. |
| `ReviewEvalArtifactReplay.Project`, `ReviewEvals.Score` | V-8 uses the persisted counter and the actual YAML expectation and score. Live admission is excluded. |
| `ReviewCliProfileTests`, `C2297CodexReviewerLedgerTests`, nearest `ReviewCliFailureWorkflowTests` and `TestDbFixture`, `ScriptedCodeHost`, `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests`, `PlanCheckpointClassSelectionGuardTests` and `HistoricalCheckpointCaseSelectionTests` | CP-1 uses the shared PostgreSQL clone and per-case scratch. Repository readers qualify separately. CI scanners use the class names and namespace in the manifest. |

### Delivery inventory

The slice adds accounting on an existing in-process completion path. The runner produces a result by CLI handle and the fan-out consumes it into a persisted review child and run. V-5 checks the durable run ID, child ID and group, both distinct persisted handles, and the final durable child output with attempt count and accepted check. It observes the same handle twice while busy, both eligible completions after their tasks finish, and stale and fresh replay. The fixture supplies the eval's gate status so scoring reaches the completed branch. The fixture scripts the CLI process and GitHub adapter. It exercises the real runner, parser, fan-out, PostgreSQL and grader. The existing CLI handle remains memory-only across process loss, and no new queue delivery boundary is introduced.

### Proves it works now

| ID | Recipe and variant | Layer and classification | Oracle |
|---|---|---|---|
| V-1 | `Configured_codex_reviewer_records_exact_estimated_cost` submits a trimmed Astra request with an upper-case key, 2,000 ordinary input tokens, 100 output tokens and a Claude multiplier of 9. | Runner and JSONL Unit, red at the predecessor. | Explicit model, unchanged counters, $0.006000 and `api-equivalent`. |
| V-2 | `Codex_prices_the_cached_subset_and_final_snapshot_once` sends two synthetic cumulative snapshots. Final Sol usage is 17,343/14,208/6 with an extra reasoning count. | Adapter and runner Unit, red. | Last message and counters only, $0.013581 from the hand-computed $0.0135807. |
| V-3 | `Unmatched_codex_model_records_unpriced_zero` and `A_run_profile_reaches_the_cli_with_its_model_and_the_usage_records_the_cli_name_and_version` exercise an explicit lookup miss, an omitted model with a key literally named `unknown`, and the empty table. | Runner Unit, red. | Zero, `unpriced`, usable counters, completed answer, and CLI provenance. |
| V-4 | `Unusable_codex_usage_records_unpriced_zero` exercises cached usage greater than total, a negative value in each counter, fractional cached usage, each field missing, Int64 overflow, omitted usage, JSON null and explicit zero. | Adapter and runner Unit, red. | Completed answer, exact display counts, zero, and `unpriced`. |
| V-5 | `Codex_reviewer_retry_counts_each_completed_invocation_once` completes invalid ABF, persists a pending new handle, then accepts valid ABF on retry. Another writer increments the stored run before the second consume. Two walkers capture the same pending attempt. | PostgreSQL Integration with real fan-out, red. | First child/run $0.013581/$0.038581, final child/run $0.016761/$0.045761, 18,543 input, 66 output, exactly two invocations, a single accepted child output, zero parent usage, and replay adds nothing. |
| V-6 | `Unusable_codex_rates_record_unpriced_zero` exercises a missing cached rate, a negative rate, storage overflow and decimal overflow. | Typed config through runner Unit, red. | Same answer and counters, zero USD, and `unpriced`. |
| V-7 | `With_no_profile_configured_the_reviewer_request_names_none` and `The_codex_profile_runs_codex_exec_read_only_with_the_prompt_on_stdin_and_reads_its_events`. | CLI contract Unit, predecessor parity. | Claude retains $0.01 and the default model/profile contract. Codex adapter retains raw $0 and reported counters. V-3 also checks pinned $0 through the run with an empty table before it checks the basis. |
| V-8 | V-5 projects the persisted run through the actual eval grader with YAML `maxCostUsd: 0.045760`. | PostgreSQL Integration, red. | Exactly one scored check. Persisted $0.045761 fails that cap. Predecessor $0.029000 passes it. |
| V-9 | `Configured_codex_receipt_remains_priced_at_the_microdollar_boundary` requests Luna with one cached token and a $0.50 or $0.00 cached rate. | Runner Unit, red. | $0.000001 for an exact positive midpoint. The intentional zero rate records $0 and `api-equivalent`. |

### Guards the regression

- R-1 uses V-1 and V-2 to catch wrong model lookup, Claude multiplier leakage, a double-charged cached prefix and cumulative snapshot accumulation. The expected decimals are literal.
- R-2 uses V-3 and V-6 to distinguish absent or unusable prices from a genuinely priced zero.
- R-3 uses V-4 to catch silent acceptance of suspect usage and loss of valid display counts.
- R-4 uses V-9 to catch banker's rounding and to keep an intentional free call classified as priced.
- R-5 uses V-5 to catch dropping a completed malformed answer, aggregating its cost twice, charging a pending poll, or adding reviewer spend through the parent.
- R-6 uses V-5 to catch overwriting an independently updated run cost and charging the same persisted handle twice.
- R-7 uses V-8 to catch a missing projected run delta leaving `maxCostUsd` spuriously satisfied.
- R-8 uses V-7 and the empty-table assertion in V-3 to guard the predecessor cost behavior.

### Guard inventory

| Guard | Plan assertion | Positive control |
|---|---|---|
| G-1 | D-1 and D-2 resolve the trimmed exact model key case-insensitively. | PC-1 |
| G-2 | D-2 never prices an omitted/unknown model or lookup miss. | PC-2 |
| G-3 | D-1 rejects an incomplete or negative rate row. | PC-3 |
| G-4 | D-3 refuses arithmetic and storage overflow without losing the answer. | PC-4 |
| G-5 | D-3 prices only the final cumulative snapshot. | PC-5 |
| G-6 | D-3 subtracts cached input from total before charging the ordinary rate. | PC-6 |
| G-7 | D-3 rounds each receipt once, midpoint away from zero. | PC-7 |
| G-8 | D-4 requires a complete integer, nonnegative, nonzero snapshot with cached input within total. | PC-8 |
| G-9 | D-4 preserves only valid display counters even when the price is unusable. | PC-9 |
| G-10 | D-5 records a real configured zero as `api-equivalent` even when the total is zero. | PC-10 |
| G-11 | D-6 charges each completed invocation once, including one rejected as malformed ABF. | PC-11 |
| G-12 | D-6 keeps fan-out parent usage empty so the executor cannot charge child usage again. | PC-12 |
| G-13 | D-6 adds the delta to the currently persisted run total under its lock. | PC-13 |
| G-14 | D-6 does not charge a stale attempt consumption or charge again after settlement. | PC-14 |
| G-15 | D-6 refuses superseded handles and closed or advanced iterations. | PC-15 |
| G-16 | D-6 restricts the new run delta to a completed direct Codex CLI attempt and excludes chain/cache provenance. | PC-16 |
| G-17 | D-6 keeps positive accumulated estimates classified as `api-equivalent` after an unpriced retry. | PC-17 |
| G-18 | D-5 emits a structured unpriced-completion diagnostic without logging prompt or output. | PC-18 |
| G-19 | Stored run cost reaches the post-execution eval cap. | PC-19 |
| G-20 | D-6 charges no new delta on a pending poll. | PC-20 |
| G-21 | D-6 saves the child and run atomically. | PC-21 |

### Positive controls

These are recipes for SourceLanding Mutation. Testing policy v2 sets zero mutation runs in TestDesign, Code and Review. On the landing snapshot, confirm the source anchor and select only the named method with `/*/*/ClassName/ExactTestMethod` for the broken and restored runs. Match the named assertion and rerun green after restoration. All names below are in the two CP-1 Review classes unless named otherwise.

- PC-1 changes the rate comparison to ordinal case-sensitive. `Configured_codex_reviewer_records_exact_estimated_cost` fails at $0.006000.
- PC-2 lets the result model `unknown` select its explicit table key when the request omits `-m`. `Unmatched_codex_model_records_unpriced_zero` fails at zero in the omitted-model case.
- PC-3 treats a null cached rate as 0. `Unusable_codex_rates_record_unpriced_zero` fails at zero in the incomplete-row case.
- PC-4 replaces the rounded microdollar storage bound with the decimal conversion bound. `Unusable_codex_rates_record_unpriced_zero` fails at zero in the storage-overflow case.
- PC-5 retains the first parsed completion snapshot. `Codex_prices_the_cached_subset_and_final_snapshot_once` fails at the literal final token counts.
- PC-6 uses total input in the ordinary input bucket. `Codex_prices_the_cached_subset_and_final_snapshot_once` fails at $0.013581.
- PC-7 rounds an exact half microdollar down. `Configured_codex_receipt_remains_priced_at_the_microdollar_boundary` fails at $0.000001.
- PC-8 removes the cached-within-total check. `Unusable_codex_usage_records_unpriced_zero` fails at the `unpriced` basis for cached greater than total.
- PC-9 preserves the raw negative input display counter. `Unusable_codex_usage_records_unpriced_zero` fails at the exact `(0, 100)` display pair.
- PC-10 chooses `unpriced` whenever the computed amount is zero. `Configured_codex_receipt_remains_priced_at_the_microdollar_boundary` fails at `api-equivalent` for the explicit zero rate.
- PC-11 adds the delta only after successful ABF parsing. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at the first persisted $0.038581 run total.
- PC-12 returns accumulated child USD as fan-out parent usage. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at the null parent usage assertion.
- PC-13 reads the tracked run total before the separate writer's commit. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at $0.045761.
- PC-14 allows a stale completion to replace a terminal child by removing the stored status and attempt checks. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at the unchanged replayed run total.
- PC-15 targets `ReviewWalk.SaveReviewerIfCurrentAsync`. In separate variants, omit the stored handle comparison, omit the latest iteration comparison, and omit the Closed status predicate. `C2297CodexReviewerLedgerTests.Codex_reviewer_retry_counts_each_completed_invocation_once` commits each competing change after preflight. Expect the superseded handle or the unchanged child and $0.042581 run assertions to fail.
- PC-16 targets the `codexCharge` selection in `ReviewReviewSteps.FanOutAsync`. In the chain variant, choose any completed positive `Usage.CostUsd` without requiring CLI provenance or a polled handle. In the cache variant, add a completed hit's `Cache.SavedUsd` as its run delta. `C2297CodexReviewerLedgerTests.Codex_reviewer_retry_counts_each_completed_invocation_once` requires the seeded $0.025000 run total in both cases. Its real chain records positive child spend and its real cache hit records $0.003180 in savings.
- PC-17 targets `ReviewReviewSteps.Usage`. Replace the Codex retry's merged basis with `usage.CostBasis` for every receipt. `C2297CodexReviewerLedgerTests.Codex_reviewer_retry_counts_each_completed_invocation_once` fails the mixed retry assertion expecting $0.013581 and `api-equivalent` after a valid unpriced completion.
- PC-18 targets the completion event in `CliReviewAgentRunner.ExecuteAsync`. Keep the `UnpricedReason` field and pass null in place of `unpricedReason`. `ReviewCliProfileTests.Unmatched_codex_model_records_unpriced_zero` fails at the exact reason assertion for a lookup miss or an omitted model. The same method verifies that neither the prompt marker nor the answer marker appears in the logs.
- PC-19 substitutes zero for projected stored cost. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at the scored $0.045761.
- PC-20 adds the child's already recorded first-attempt amount to the current run delta when repolling the still-pending retry. `Codex_reviewer_retry_counts_each_completed_invocation_once` fails at the unchanged run cost during a pending poll.
- PC-21 targets `ReviewWalk.SaveReviewerIfCurrentAsync`. Move the child save ahead of the run cost assignment and commit it separately, then save the run. `C2297CodexReviewerLedgerTests.Codex_reviewer_retry_counts_each_completed_invocation_once` injects an EF save failure whenever the run cost is modified. Expect the assertion that stored child output, tokens and cost match the pending receipt to fail.

Round one mapped 21 guards to 21 controls. Round two adds the six controls below. Controls executed 0 by policy.

### Out of scope

- Shell launches, live providers, production billing, authoritative seeded rates, historical repricing, GitHub changes, CLI restart/recovery and actual Git checkout. The test substitutes preserve the existing argument, parser and handle contracts.
- A live PR admission run because the slice changes no admission inputs or gates. The eval uses a fixture-supplied later status and the actual scorer reaches its cost comparison.
- Crash and transient-write recovery of paid direct reviewer calls beyond graceful shutdown is outside this slice. CARD-2309 carries the initial launch before its pending handle is durable and a failed receipt write after a paid completion.
- The RC lane handles wider platform and guard coverage. The guard receipts below cover the TestDesign request.

### Existing tests affected

`ReviewCliProfileTests` retains the direct CLI metadata, parser, profile-selection, Claude/Grok and decision contract checks. The old Codex usage record equality is now an assertion of its existing fields so a new result member can be appended without software changes in TestDesign. The direct no-rate runner case makes the new basis an independent assertion. CARD-1782 names `TestLaneCategoryGuardTests` and `TestFixtureCleanupGuardTests` for source changes. `PlanCheckpointClassSelectionGuardTests` and `HistoricalCheckpointCaseSelectionTests` cover plan/reader routing. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

`ReviewCliProfileProcessTests.A_codex_profile_runs_its_executable_parses_the_events_and_records_the_version` also consumes the result record. Its parity assertion includes the new raw snapshot so the test keeps checking every result field through `ClaudeCliProcess`. This adjacent check runs with the named Code guards. CP-1 keeps its two original classes.

Empty-table parity preserves the completed answer byte for byte and records zero USD. The new retained Codex attempt header intentionally replaces `Reported cost USD: 0` with `Recorded cost USD: 0` and adds `Cost basis: unpriced`. This is an additive artifact-format change. The trace reader resolves either cost field, and historical headers without a cost basis remain readable.

### Predecessor evidence

The product source at `d7daff085f3f81b2ce6c5c164697e00d48b20db6` matches the pushed Plan SHA `1215b739da9880abd208165881a1a5c60cee3e27`. The clean, leased Linux row executed 41 results. Of those, 17 passed, 24 failed at the targeted assertions, and none skipped. The first attempt at `cddb8395ec47cd3807dd892bc79aed695db14afc` executed zero tests because the fixture addressed the ABF check as `Id`. The second test-only commit corrected it to `CheckId`. Only the second attempt supplies red evidence.

| Result | Observed predecessor oracle |
|---|---|
| Priced Astra and Sol | Expected $0.006000 and $0.013581, observed $0 in both cases. Final snapshot counters and answer assertions passed before the cost assertion. |
| Microdollar boundary | Midpoint expected $0.000001 and observed $0. The intentional $0 case reported `actual` with `api-equivalent` expected. |
| Invalid and absent prices | The empty table, distinct-model miss, omitted request model and four unusable rate cases reached zero USD and then failed on expected `unpriced`, observed `actual`. |
| Invalid usage | All 12 cases reached the grouped usage assertions and failed on expected `unpriced`, observed `actual`. Negative and overflowed display counters also failed their exact counter oracle. |
| Retry ledger and eval | The first receipt expected child $0.013581 and run $0.038581, observed $0 and $0.025000. The final child expected $0.016761, observed $0. The stored run and projected score expected $0.045761, observed $0.029000. The cap check expected false, observed true. Both invocations, correct persisted child identity, accepted check, counters, retry output and replay setup were reached. |
| Parity | Claude retained its pinned $0.01, the captured Codex adapter reported raw $0, the empty-table Codex runner reached its $0 assertion, and the other existing profile/adapter contract results passed. |

```text
CHECKPOINT CP-1-base commit=d7daff085f3f81b2ce6c5c164697e00d48b20db6 build=ok filter=/*/Antiphon.Tests.Review/(ReviewCliProfileTests*)|(C2297CodexReviewerLedgerTests*)/* executed=41 passed=17 failed=24 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/checkpoints/c2297-base-proof/CP-1-base-20261206-084150-996a/run.trx slot=granted waited=0s dirty=0 source=d7daff085f3f81b2ce6c5c164697e00d48b20db6 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1-base EXIT CODE: 1
```

### Repository guards

The clean TestDesign receipts used the test-only predecessor SHA. The selection ran two lane-category results, six plan-selection results including `C2082_Repository_readers_belong_to_the_invariant_namespace`, one historical CARD-2082 result and one fixture cleanup result. Each passed. The final plan retains the same CP-1 class operands used by the selection audit.

```text
CHECKPOINT TD-review-guards commit=d7daff085f3f81b2ce6c5c164697e00d48b20db6 build=ok filter=/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)|(PlanCheckpointClassSelectionGuardTests*)|(HistoricalCheckpointCaseSelectionTests*)/* executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/checkpoints/c2297-guards-fresh/TD-review-guards-20261206-090129-56fe/run.trx slot=granted waited=0s dirty=0 source=d7daff085f3f81b2ce6c5c164697e00d48b20db6 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT TD-review-guards EXIT CODE: 0
CHECKPOINT TD-fixture-guard commit=d7daff085f3f81b2ce6c5c164697e00d48b20db6 build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/checkpoints/c2297-fixture-guard/TD-fixture-guard-20261206-085729-0df2/run.trx slot=granted waited=75s dirty=0 source=d7daff085f3f81b2ce6c5c164697e00d48b20db6 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT TD-fixture-guard EXIT CODE: 0
```

### Cost

- Measured predecessor row `CP-1-base-20261206-084150-996a` took 14.84 min wall. MSBuild took 10.54 min, the slot wait was 0 s, the test host took 33.93 s, and 224.31 s remain unattributed. Host startup, selected test wall time and teardown took 22.63, 3.23 and 8.07 s respectively. All 41 TRX durations give in-row p95 0.445 s and max 3.227 s. The row ran on Debian 12 on server2 with 24 cores, load 23.21/25.30/25.49 and SDK 10.0.404. Testcontainers reported ready at 12.44 s on its own clock. Migration and clone durations remain unknown. The assembly uses one store and the witness owns one clone.
- Ordinary V/R planning floor for CP-1 is 30 min including its single build and exact two-class filter. Expected elapsed is about 15 min on the measured lane. Allowance derives to 70 min with an independent 10 min slot wait. Setup plus ordinary plus mutation is about 30.72 min budgeted using one measured 43 s cold checkpoint-tool bootstrap, 30 min for CP-1, and 0 min for PC execution under testing policy v2. Existing initialized launchers avoid the bootstrap. TestDesign also incurred one rejected compile-only row of 5.75 min wall.
- Combining the profile and integration filters avoids a second isolated Antiphon.Tests build, about 10.54 min based on the observed compile alone. TestDesign guard verification is outside CP-1. A reused-output guard attempt spent 3.66 min wall and was refused at custody after TUnit passed its nine tests. The fresh main guard row took 15.60 min wall and the server-free guard took 2.13 min wall (75 s admission).
- Ran the class-cost refresh and roster export owners against ignored Linux sample files, yielding 40 profile results / 10.7 s and one ledger result / 3.2 s. The Windows-table preview produced no entries for either class. Its owner accepts Linux timing only as a secondary sample for a class with an existing Windows row. Current tracked roster and policy have no entries for these classes. Windows qualification supplies the primary measurements for any future pins.

### Round one Code handoff

Use the confirmed test-only predecessor in the TestDesign history as the red evidence. Implement S1 and D-1 through D-6, including direct CLI provenance, the stored attempt guard, and atomic addition to the current run cost. Run CP-1 on the pushed fix and require 41 passed, zero failures or skips. Inspect the fresh TRX for the ledger method and both exact class names. PC-15, PC-16, PC-17, PC-18 and PC-21 are bound above for SourceLanding Mutation. Server is the restart designation on activation.


## Round two receipt repairs

The product baseline is `0675344caf2fba3a2aef9d17bd93f59f98e56600`, reviewed in task `8e88a50d`. The original landing owner is `a7448fac-e5a8-4a40-b2d4-c07151b0aacc`. The six new witnesses run on test-only descendants of the baseline and on the committed repair. The integration scenarios use a pinned fixture workflow, recorded CLI responses and the assembly-owned PostgreSQL fixture with isolated database clones. No native OS branch changes.

| Witness | Regression | Expected observable result |
|---|---|---|
| V-10 `Shutdown_at_receipt_lock_resumes_with_both_charges_once` | R-9 protects the receipt from the executor's shutdown recovery save. | A database interceptor cancels the shutdown token on the receipt write lock. The real executor releases and resumes the walk, gets to its gate, and stores $0.016761 on the child and $0.045761 on the run with two invocations. |
| V-11 `Concurrent_consumers_reserve_one_paid_retry_before_launch` | R-10 protects first-receipt acceptance and retry identity under competing writers. | A barrier releases two independent database contexts after both poll the same malformed first answer. One retry starts, sees its handle and the first charge already stored, then contributes its own charge exactly once. |
| V-12 `Superseded_unpriced_answer_cannot_fill_the_reviewer_cache` | R-11 makes cache publication contingent on the accepted receipt for every price. | An independent writer replaces the handle of an unpriced completion before acceptance. Another matching run misses and the later accepted result records an unpriced cache miss. |
| V-13 `Retained_Codex_attempts_export_their_own_estimate_and_basis` | R-12 keeps per-attempt spend and basis through artifact writing and execution trace mapping. | The real runner writes the two retained attempts. Their spans report $0.013581 and $0.003180 with `api-equivalent` on each. |
| V-14 `Configured_codex_receipt_remains_priced_at_the_microdollar_boundary` | R-13 preserves exact microdollar rounding before conversion to stored USD. | The cached rate of $0.4999999999999999999999999999 with one cached token records zero and `api-equivalent`, alongside the existing exact-midpoint and free cases. |
| V-15 `Paid_node_after_a_boundary_reviewer_reaches_the_gate` | R-14 protects the workflow from a run-total write exceeding the storage column. | A real priced reviewer takes the run to the cap. The following paid Prompt node retains its own $0.000001, the run reaches its gate at the cap, and the paid node carries the clamp warning. |

The reviewer receipt has a dedicated EF transaction and tracker. The run write lock serializes the read of the latest iteration and the guarded transition from the exact pending handle and attempt. For invalid ABF a conditional update advances the attempt and handle, and the same transaction records the first receipt before the runner can launch the retry. The in-memory runner admits that reserved handle once and retains its existing restart loss semantics. Completed receipts use the database command budget independently of executor shutdown. The cache receives a completed answer only after the matching child save. Exact per-million rate coefficients are combined at a common decimal scale in microdollars and rounded once before conversion to USD. Per-attempt trace estimates are recorded apart from provider-reported fields. A run total caps at the database limit, with a structured warning and a persisted warning on the node whose addition capped it. Activation still requires a SERVER restart and the configured-rate live comparison.

CP-1 preserves its two class operands and now requires 46 results. The separate trace class runs V-13 and R-12. The CLI process class and the named repository guards run as scoped rows. Reuse CP-1's verified build for same-project rows and take a fresh build for the server-free fixture guard. The repository invariant is that retained checkpoint class operands resolve, repository readers are owned by the Invariants namespace, category membership is complete, and Git fixtures use safe cleanup. The only named server integration classes in the same-project selection are the ledger and CLI process class. The freshness and provenance requirements apply to every row.

### Round two positive controls

- PC-22 targets `ReviewReviewSteps.FanOutAsync`. Use the shutdown token for the completed receipt save. `C2297CodexReviewerLedgerTests.Shutdown_at_receipt_lock_resumes_with_both_charges_once` fails when the release read still shows the pending retry and the old run total.
- PC-23 targets `ReviewReviewSteps.FanOutAsync`. Start the malformed-answer retry before accepting and reserving the current receipt. `C2297CodexReviewerLedgerTests.Concurrent_consumers_reserve_one_paid_retry_before_launch` fails at retry count, handle-at-launch or first-charge-at-launch.
- PC-24 targets `ReviewReviewSteps.FanOutAsync`. Queue the cache entry before validating and saving the exact receipt. `C2297CodexReviewerLedgerTests.Superseded_unpriced_answer_cannot_fill_the_reviewer_cache` fails at the expected fresh miss.
- PC-25 targets `CliReviewAgentRunner.CallAsync`. Retain raw adapter USD for Codex attempts. `ReviewExecutionTraceBuilderTests.Retained_Codex_attempts_export_their_own_estimate_and_basis` fails at the two attempt costs. In the basis variant, retain each estimate and omit the basis; the same method fails at the two basis values.
- PC-26 targets `CliReviewAgentRunner.PriceCodex`. Restore division in decimal before USD-scale rounding. `ReviewCliProfileTests.Configured_codex_receipt_remains_priced_at_the_microdollar_boundary` fails at zero for the below-midpoint case.
- PC-27 targets `ReviewWalk.SaveIfOpenAsync`. Replace the run's `ReviewCost.Add` with raw addition. `C2297CodexReviewerLedgerTests.Paid_node_after_a_boundary_reviewer_reaches_the_gate` fails the gate status assertion. In the warning variant, keep the run cap and omit its `RecordCostWarnings` call. The same method fails at the persisted flag.

## Round three review spend repairs

The repair baseline is `554bcb3a65a9f89780a664cb113bc28721abc264` from Review `03167013`. Landing owner remains `a7448fac-e5a8-4a40-b2d4-c07151b0aacc`. Spend adjustments use the existing node warning storage. The run ceiling is inclusive for exact spend, and the run-cap warning records an excess. Live scoring and retained eval state use that warning to reject budgets at or below the ceiling. Older retained state defaults to its recorded total. No migration or OS branch changes.

| Witness | Regression | Expected observable result |
|---|---|---|
| V-16 `Invalid_provider_charge_preserves_prior_spend_and_budget_verdict` | R-15 rejects negative and non-finite provider cost headers before adding spend. | The real HTTP completion adapter accepts the response text. Its node records zero, with an invalid-cost warning logged and persisted. The run stays at $0.045761 and fails the $0.045760 cap. |
| V-17 `Paid_prompt_fallback_caps_the_node_and_preserves_both_calls` | R-16 applies the same storage ceiling to a paid Prompt aggregate. | A paid schema failure and a paid success each retain $500,000,000,000 in the attempt list. The node and run persist $999,999,999,999.999999 with clamp warnings and reach the gate. |
| V-18 `Ceiling_budget_distinguishes_exact_spend_from_capped_spend_in_live_and_replay` and V-15 | R-17 keeps the overflow flag in live and retained eval scoring. | A ceiling budget passes when spend exactly meets it and fails with a persisted overflow warning. The verdict survives retention and loading. |
| V-19 `Shutdown_at_receipt_commit_resumes_with_both_charges_once` | R-18 tests graceful shutdown during the receipt transaction's commit. | The shutdown token is canceled at commit. The release read already has $0.016761 on the child and $0.045761 on the run. The resumed walk reaches the gate with the same two totals and two invocations. |
| V-20 `Empty_rate_table_attempt_reads_like_the_historical_header_with_an_explicit_basis` | R-19 preserves historical trace-reader compatibility. | Both headers parse to zero with identical answers. The fresh retained header reports `unpriced`. |

CP-1 reuses its original filter. The trace and eval classes cover V-13, V-18 and V-20. Use the verified CP-1 output for the separately filtered same-project rows, including CLI process parity and the named guards. Build the server-free fixture guard in its own fresh output. The applicable invariants cover test category ownership, repository-reader ownership, checkpoint class selection, policy contracts, layer boundaries and safe Git fixture cleanup. These are bounded class selections. The CP-1 cold build keeps its 30-minute budget, and the separately filtered rows reuse that build within the same 30-minute per-row ceiling. The server-free build's historical row took 2.13 minutes including slot wait.

PC-1 through PC-27 and every named variant remain pending. PC-28 through PC-33 and their variants are in the [unbound round-three candidate](../mutations/2026-12-06-card-2297-round-three-candidate.md). All are pending for SourceLanding Mutation.
