# CARD-2297 · Reviewer cost price table

2026-12-10 · Investigate · Compared read-only to `origin/master` `4e3bfb2e7bc5449509b64a46cb2e38272053f4e6`. The brief pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` is an ancestor; `git diff` of the pricing files between that pin and the tip is empty. No tests were run. GitHub #152 was read as a public page and was still open, labelled `status:review`.

CARD-2297 (InProgress, external #152) asks for a per-provider price table that overrides a wrong or missing CLI cost, a per-node record of whether the figure came from the CLI or the table, and the same token-and-price path for Codex. All three are on master, including the 2026-12-06 comment that the table must also price Claude models the CLI already knows and that the footer and eval reports name the table. The card can close Done.

## Acceptance

| Point | Verdict | Evidence |
| --- | --- | --- |
| 1. `Review:Providers:<id>:Prices` (or a gateway lookup) prices recorded input, output, cache read and cache write, and overrides the CLI figure when configured | Met | `b89606af286b60b7092ef3a60609101dcdb1f97a`, follow-up `cb57675f1d70a43fe3e007b04cb2f075a0b7dc71` |
| 2. Record CLI-reported vs price-table per node (relates to #76) | Met | `ReviewNodeExecutions.CostSource` and `CostTable` |
| 3. Codex records tokens and is priced the same way | Met | `CodexCliAdapter` split plus `ReviewModelPricing.Price` |

No code gap remains. No overlap with the in-flight files named in the brief (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` refresh/round/decide/thread sync, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheck` / parser / `FileConventions` / `ReviewCatalogue`).

## Point 1 — price table overrides the CLI figure

`ReviewProviderPriceSettings.Prices` is `Review:Providers:<id>:Prices:<model>`, rates in USD per million tokens. `ReviewModelPrice.Cost` is uncached input × `Input` + output × `Output` + cache read × `CacheRead` + cache write × `CacheWrite`, divided by one million. An unset cache rate uses `Input`. `server/Application/Settings/ReviewProviderPriceSettings.cs:14,27,76`. A negative rate refuses startup. `server/Composition/AntiphonComposition.cs:165`.

`ReviewModelPricing.Price` uses that row for every model in the CLI's `modelUsage` when the provider has any prices and `TrustCliCost` is false. A model matches its recorded id, then the base id (strip `[1m]`, `@version`, or a `-YYYYMMDD` suffix), then the requested model for the main model only, then `*`. Every matched model sums the table. A model with no row keeps that model's CLI `costUSD`, and the call is `mixed`. No table, an empty `modelUsage`, or `TrustCliCost` on a CLI that reports a cost keeps the CLI `total_cost_usd` scaled by `PriceMultiplier`. The table itself is never scaled. `server/Application/Review/ReviewModelPricing.cs:37-73`.

Claude Code fills that split from `modelUsage` (`inputTokens`, `outputTokens`, `cacheReadInputTokens`, `cacheCreationInputTokens`, `costUSD`), and falls back to the result `usage` object when `modelUsage` is absent. `server/Infrastructure/Review/ClaudeCliProcess.cs:343-374`. One-shot reviewers call `Price` and store `cost.CostUsd` and `cost.Source`. `server/Application/Review/CliReviewAgentRunner.cs:301,342-346`. The `claude-cli` decision and completion dialects use the same pricer. `server/Infrastructure/Review/ClaudeCliModels.cs:43-49,96-101`, `server/Composition/AntiphonComposition.cs:1686`.

The 2026-12-06 comment is the follow-up commit: a Claude model the CLI knows is priced from `modelUsage` at the gateway rows (the `[1m]` and dated-id forms find the base row), and the result names the table (`Name`, else the provider id). `TrustCliCost` is the opt-out for an instance billed at the CLI's own list price. Codex still uses the rows when that switch is on, because Codex reports no cost.

The wanted text allows a gateway price lookup instead of a configured table. Master implements the configured table. There is no live gateway price fetch.

Contract tests, not executed in this pass: `ReviewModelPricingTests` methods `A_price_row_overrides_the_cli_figure_for_a_gateway_model_and_no_row_keeps_it`, `A_claude_model_the_cli_knows_is_priced_from_its_model_usage_at_the_gateway_table_and_the_table_is_named`, and `The_claude_cli_decision_and_completion_dialects_are_priced_from_the_table_and_say_which_table`. The Opus fixture there is the comment's 1.5× case: CLI `total_cost_usd` 6.525 versus table 4.42. `tests/Antiphon.Tests/Review/ReviewModelPricingTests.cs`.

## Point 2 — per-node CLI vs price table

#76's `CostBasis` stays `actual` or `api-equivalent` (`server/Domain/Entities/ReviewEngine.cs:324`). The CLI-versus-table distinction is a separate column, so the two do not overwrite each other.

`ReviewNodeExecution.CostSource` is `cli`, `price-table`, `mixed`, or `unpriced`. `CostTable` names the provider table, the CLI and version (`claude-code 2.1.261`), or both joined by ` + `. `server/Domain/Entities/ReviewEngine.cs:326-338`. Columns: migrations `20261206140000_AddReviewNodeCostSource` (`character varying(16)`) and `20261207193147_AddReviewNodeCostTable` (`character varying(64)`). Mapped at `server/Infrastructure/Data/ReviewEngineModel.cs:449-450`.

The executor copies both onto the node whenever the step's usage carries a source. That covers reviewers and the claude-cli decision and completion nodes. `server/Application/Review/ReviewWorkflowExecutor.cs:421-425`. Reviewer fan-out children combine sources the same way. `server/Application/Review/Execution/ReviewReviewSteps.cs:1533-1537`.

The ShowCost footer appends `priced: …` once any execution recorded a source, including the table name. `server/Application/Review/Execution/ReviewRunUsage.cs:463-465`. Eval cases expose the same rows as `Pricing` / `PricedBy`. `server/Application/Review/ReviewEvals.cs:478-484`. Operator text: `docs/features/012-review-engine/getting-started.md:1102-1138`.

The reviewer's raw `call-{id}` artifact keeps the CLI's own `total_cost_usd` and names the CLI table. `server/Application/Review/CliReviewAgentRunner.cs:651-655`. The node stores the overridden figure. That split is what the follow-up asked for (the log line prints both: priced cost and "CLI reported").

Schema witness, not executed here: `ReviewNodeCostSourceSchemaTests.Migrated_cost_source_column_round_trips_through_app_db_context`.

## Point 3 — Codex

`ReviewCliProfiles.Codex` is provider `codex-cli` and does not set `ReportsCost` (only Claude Code does). `server/Application/Interfaces/ReviewCliProfiles.cs:58-61,74-78`.

`CodexCliAdapter.Parse` reads `turn.completed.usage`: `input_tokens`, `output_tokens`, `cached_input_tokens`, and `cache_write_input_tokens` when present. Cached tokens are subtracted from input so the uncached share is what the input rate prices. The result's own cost is 0. The split is `ClaudeCliResult.Models`, the same list `ReviewModelPricing.Price` reads. `server/Infrastructure/Review/CliProfileAdapters.cs:197-204`.

With a `Review:Providers:codex-cli:Prices` row (or `*`), the cost is the table and the source is `price-table`. With no row, the source is `unpriced` and the stored amount stays 0, which the type treats as "no figure", not a real zero bill. `TrustCliCost` does not skip Codex.

Contract test, not executed here: `ReviewModelPricingTests.Codex_records_its_token_split_and_is_priced_from_the_table_else_recorded_unpriced` (captured `codex-cli 0.172.0` shape: 3135 uncached + 14208 cache read + 600 out → `0.0105558` at Input 1 / Output 10 / CacheRead 0.1). `ReviewCliProfileTests.A_run_profile_reaches_the_cli_with_its_model_and_the_usage_records_the_cli_name_and_version` records Codex as `unpriced` when no row is configured.

## Remaining uncertainty

This pass did not read the running instance's `Review:Providers` section. `server/appsettings.json` has no review price rows; rates are operator configuration, documented in getting-started. Until a row is configured, Claude keeps the CLI figure (`cli`) and Codex stays `unpriced` at 0. That is the specified unconfigured behaviour, not a missing code path.

GitHub #152 was still open when read. Closing it is separate from the code already on master.

## Not done, noted

No code change. Close the card Done; close GitHub #152 when the operator wants the issue shut.
