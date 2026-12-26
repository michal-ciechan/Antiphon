using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #152: a <c>Review:Providers:&lt;id&gt;:Prices</c> row prices a one-shot reviewer from its recorded tokens instead of the
/// CLI's own figure (which prices a gateway model Claude Code does not know at its default rate, and is absent for Codex), the
/// node records where its cost came from, and the published cost line says so. No process starts.
/// </summary>
[Category("Unit")]
public class ReviewModelPricingTests
{
    // A gateway model Claude Code does not know: it priced 100k fresh in, 200k cache read, 10k cache write, 5k out at its
    // default rate ($5 / $25 per million) and reported that as total_cost_usd.
    private const string ClaudeGatewayResult = """
        {"type":"result","is_error":false,"result":"@abf 1 review-findings/1.0\n=== end","total_cost_usd":0.8125,
         "usage":{"input_tokens":100000,"cache_read_input_tokens":200000,"cache_creation_input_tokens":10000,"output_tokens":5000},
         "modelUsage":{"gateway-cheap":{"inputTokens":100000,"outputTokens":5000,"cacheReadInputTokens":200000,"cacheCreationInputTokens":10000,"costUSD":0.8125}}}
        """;

    private const string CodexTurn = """
        {"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"@abf 1 review-findings/1.0\n=== end"}}
        {"type":"turn.completed","usage":{"input_tokens":17343,"cached_input_tokens":14208,"cache_write_input_tokens":0,"output_tokens":600,"reasoning_output_tokens":0}}
        """;

    private const string Findings = """
        @abf 1 review-findings/1.0
        === checks
        SEED-0001 pass
        === end
        """;

    private static Dictionary<string, ReviewProviderPriceSettings> Table(string provider, string model, ReviewModelPrice price) =>
        new(StringComparer.OrdinalIgnoreCase) { [provider] = new ReviewProviderPriceSettings { Prices = { [model] = price } } };

    [Test]
    public void C392_a_model_the_price_table_has_no_row_for_is_named_on_the_call_and_once_on_its_warnings()
    {
        // The CLI pin moved opus to claude-opus-5-6 while the instance's table only priced the 5.5 models.
        var answer = new ClaudeCliResult("x", "claude-opus-5-6", 0, 0, 1.5m)
        {
            Models = [new ClaudeCliModelUsage("claude-opus-5-6", 1_000_000, 100_000, 0, 0, 1.5m)],
        };
        var table = Table("claude-cli", "claude-opus-5-5", new ReviewModelPrice { Input = 2m, Output = 10m });

        var priced = ReviewModelPricing.Price(table, ReviewCliProfiles.ClaudeCode, "claude-opus-5-6", answer, null);
        priced.ShouldBe(new ReviewPricedCost(1.5m, ReviewModelPricing.Cli, "claude-code + unpriced claude-opus-5-6") { Unpriced = "claude-opus-5-6" },
            "the CLI's figure, and the table label names the model, so the eval pricing block lists it");
        ReviewModelPricing.Price(null, ReviewCliProfiles.ClaudeCode, "claude-opus-5-6", answer, null)
            .ShouldBe(new ReviewPricedCost(1.5m, ReviewModelPricing.Cli, "claude-code"), "no table: nothing to warn about");
        table["claude-cli"].TrustCliCost = true;
        ReviewModelPricing.Price(table, ReviewCliProfiles.ClaudeCode, "claude-opus-5-6", answer, null).Unpriced
            .ShouldBeNull("a table that trusts the CLI's figure");

        var run = new ReviewRun { Subject = new ReviewSubject() };
        var walk = new ReviewWalk(Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection()), null!, null!, run,
            new ReviewIteration { Iteration = 1 }, null!, TimeProvider.System);
        var child = new ReviewNodeExecution { NodeId = "reviewer", ItemKey = "g1", Warnings = ["earlier note"] };
        var usage = new ReviewAgentUsage("claude-cli", "claude-opus-5-6", ReviewTransport.OneShot, 1, 1, priced.CostUsd, "actual", "claude-code", null,
            priced.Source) { CostTable = priced.Table, UnpricedModels = priced.Unpriced };
        ReviewReviewSteps.Usage(walk, child, usage);
        ReviewReviewSteps.Usage(walk, child, usage);
        child.Warnings.ShouldBe(["earlier note", "unpriced-model: claude-opus-5-6, priced by the CLI's figure (no row in the price table)"],
            "a second attempt adds no second warning");
    }

    [Test]
    public void C392_the_reviewer_tiers_default_to_full_model_ids_and_the_effective_config_says_which_tiers_are_aliases()
    {
        var cli = new ReviewAgentCliSettings();
        cli.Models.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => (m.Key, m.Value))
            .ShouldBe([("cheap", "claude-haiku-5-5"), ("deep", "claude-opus-5-6"), ("standard", "claude-sonnet-5-6")]);
        cli.DefaultModel.ShouldBe("claude-sonnet-5-6");
        cli.ResolveModel(ReviewCliProfiles.ClaudeCode, "standard", ["standard", "deep"]).Value.ShouldBe("claude-sonnet-5-6",
            "a CLI pin bump alone no longer changes the model a tier runs");

        cli.Models["deep"] = "opus";
        ReviewEffectiveTierModel.Of(cli).ShouldBe([
            new ReviewEffectiveTierModel("cheap", "claude-haiku-5-5", true),
            new ReviewEffectiveTierModel("deep", "opus", false),
            new ReviewEffectiveTierModel("standard", "claude-sonnet-5-6", true),
            new ReviewEffectiveTierModel("default", "claude-sonnet-5-6", true),
        ]);
    }

    [Test]
    public void Claude_codes_result_carries_each_models_token_split()
    {
        var parsed = ClaudeCliProcess.Parse(0, ClaudeGatewayResult.ReplaceLineEndings(" "), "");

        parsed.InputTokens.ShouldBe(310_000, "the total input is unchanged: fresh plus cache read plus cache write");
        parsed.CostUsd.ShouldBe(0.8125m);
        parsed.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("gateway-cheap", 100_000, 5000, 200_000, 10_000, 0.8125m));
    }

    [Test]
    public void A_price_row_overrides_the_cli_figure_for_a_gateway_model_and_no_row_keeps_it()
    {
        var answer = ClaudeCliProcess.Parse(0, ClaudeGatewayResult.ReplaceLineEndings(" "), "");
        var price = new ReviewModelPrice { Input = 0.2m, Output = 1m, CacheRead = 0.02m, CacheWrite = 0.25m };

        var priced = ReviewModelPricing.Price(Table("claude-cli", "GATEWAY-CHEAP", price), ReviewCliProfiles.ClaudeCode, "gateway-cheap", answer, 0.5);

        // 100k x 0.2 + 5k x 1 + 200k x 0.02 + 10k x 0.25, per million: 0.02 + 0.005 + 0.004 + 0.0025. The table is never scaled.
        // GitHub #152 follow-up: each figure names its table: the provider's (no Name set) or the CLI's own (no version reported).
        priced.ShouldBe(new ReviewPricedCost(0.0315m, ReviewModelPricing.PriceTable, "claude-cli"));
        ReviewModelPricing.Price(Table("claude-cli", "another-model", price), ReviewCliProfiles.ClaudeCode, "x", answer, 0.5)
            .ShouldBe(new ReviewPricedCost(0.40625m, ReviewModelPricing.Cli, "claude-code + unpriced gateway-cheap") { Unpriced = "gateway-cheap" },
                "no row for the model: the CLI figure, scaled as before, and GitHub #392: the model is named");
        ReviewModelPricing.Price(null, ReviewCliProfiles.ClaudeCode, "x", answer, null)
            .ShouldBe(new ReviewPricedCost(0.8125m, ReviewModelPricing.Cli, "claude-code"), "no price table at all is today's behaviour");
        ReviewModelPricing.Price(Table("claude-cli", "gateway-cheap", new ReviewModelPrice { Input = 1m, Output = 2m }), ReviewCliProfiles.ClaudeCode,
            null, answer, null).CostUsd.ShouldBe(0.32m, "unset cache rates are priced at the input rate: (100k + 200k + 10k) x 1 + 5k x 2");
    }

    [Test]
    public void The_requested_model_or_the_star_row_prices_the_main_model_and_a_model_with_no_row_keeps_its_cli_share()
    {
        var answer = new ClaudeCliResult("x", "claude-opus-5-5[1m]", 0, 0, 1.5m)
        {
            Models =
            [
                new ClaudeCliModelUsage("claude-opus-5-5[1m]", 1_000_000, 100_000, 0, 0, 1.25m),
                new ClaudeCliModelUsage("claude-haiku-5-5", 10_000, 1000, 0, 0, 0.25m),
            ],
        };
        var requested = Table("claude-cli", "opus", new ReviewModelPrice { Input = 2m, Output = 10m });

        ReviewModelPricing.Price(requested, ReviewCliProfiles.ClaudeCode, "opus", answer, null)
            .ShouldBe(new ReviewPricedCost(3.25m, ReviewModelPricing.Mixed, "claude-cli + claude-code + unpriced claude-haiku-5-5") { Unpriced = "claude-haiku-5-5" },
                "opus by the requested row (2 + 1), haiku keeps the CLI's 0.25: both tables priced the call");

        requested["claude-cli"].Prices["*"] = new ReviewModelPrice { Input = 1m, Output = 5m };
        ReviewModelPricing.Price(requested, ReviewCliProfiles.ClaudeCode, "opus", answer, null)
            .ShouldBe(new ReviewPricedCost(3.015m, ReviewModelPricing.PriceTable, "claude-cli"), "the * row prices haiku: 0.01 + 0.005");
    }

    [Test]
    public void Codex_records_its_token_split_and_is_priced_from_the_table_else_recorded_unpriced()
    {
        var adapter = CliProfileAdapters.For(ReviewCliProfiles.Codex);
        var request = new ClaudeCliRequest("p", "gpt-5.6-codex", [], ".", TimeSpan.FromMinutes(1), "codex");

        var parsed = adapter.Parse(0, CodexTurn.ReplaceLineEndings("\n"), "", request);

        (parsed.InputTokens, parsed.OutputTokens, parsed.CostUsd).ShouldBe((17343L, 600L, 0m));
        parsed.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("gpt-5.6-codex", 3135, 600, 14208, 0),
            "cached_input_tokens are part of input_tokens");
        ReviewModelPricing.Price(null, ReviewCliProfiles.Codex, "gpt-5.6-codex", parsed, null)
            .ShouldBe(new ReviewPricedCost(0m, ReviewModelPricing.Unpriced), "Codex reports no cost: 0 is not a real figure");
        ReviewModelPricing.Price(Table("codex-cli", "gpt-5.6-codex", new ReviewModelPrice { Input = 1m, Output = 10m, CacheRead = 0.1m }),
                ReviewCliProfiles.Codex, "gpt-5.6-codex", parsed, null)
            .ShouldBe(new ReviewPricedCost(0.0105558m, ReviewModelPricing.PriceTable, "codex-cli"), "3135 x 1 + 600 x 10 + 14208 x 0.1, per million");
    }

    [Test]
    public void The_price_table_binds_from_review_providers_and_a_negative_rate_is_refused()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Providers:claude-cli:Prices:gateway-cheap:Input"] = "0.2",
            ["Review:Providers:claude-cli:Prices:gateway-cheap:Output"] = "1",
            ["Review:Providers:claude-cli:Prices:gateway-cheap:CacheRead"] = "0.02",
            ["Review:Providers:codex-cli:Prices:gpt-5.6-codex:Output"] = "-3",
        }).Build();
        var settings = new ReviewSettings();
        configuration.GetSection(ReviewSettings.SectionName).Bind(settings);

        var row = settings.Providers["CLAUDE-CLI"].Find("Gateway-Cheap").ShouldNotBeNull();
        (row.Input, row.Output, row.CacheRead, row.CacheWrite).ShouldBe((0.2m, 1m, (decimal?)0.02m, (decimal?)null));
        var result = new ReviewProviderPriceSettingsValidator().Validate(null, settings);
        result.Failed.ShouldBeTrue();
        result.Failures.ShouldNotBeNull().ShouldHaveSingleItem()
            .ShouldBe("Review:Providers:codex-cli:Prices:gpt-5.6-codex:Output is -3; a price per million tokens cannot be negative.");
        new ReviewProviderPriceSettingsValidator().Validate(null, new ReviewSettings()).Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task The_cli_reviewer_records_the_price_table_cost_and_its_source()
    {
        var answer = new ClaudeCliResult(Findings, "gateway-strong", 1_000_000, 10_000, 30m, "claude-code", "2.1.3")
        {
            Models = [new ClaudeCliModelUsage("gateway-strong", 1_000_000, 10_000, 0, 0, 30m)],
        };
        var review = new ReviewSettings();
        review.Providers["claude-cli"] = new ReviewProviderPriceSettings { Prices = { ["gateway-strong"] = new() { Input = 3m, Output = 15m } } };
        var agents = new ReviewAgentSettings { Cli = { CostBasis = "actual", Models = { ["standard"] = "gateway-strong" } } };

        var usage = await RunReviewerAsync(answer, agents, review);

        usage.ShouldBe(new ReviewAgentUsage("claude-cli", "gateway-strong", ReviewTransport.OneShot, 1_000_000, 10_000, 3.15m, "actual",
            "claude-code", "2.1.3", ReviewModelPricing.PriceTable)
        {
            CostTable = "claude-cli",
            // GitHub #162: the token split also records the prompt cache's part.
            CacheReadTokens = 0, CacheWriteTokens = 0, UncachedInputTokens = 1_000_000,
        });
        (await RunReviewerAsync(answer, agents, null)).ShouldBe(
            usage with { CostUsd = 30m, CostSource = ReviewModelPricing.Cli, CostTable = "claude-code 2.1.3" },
            "without a price table the CLI's figure is kept and recorded as such, named by the CLI version whose table priced it");
    }

    [Test]
    public void The_cost_line_says_where_the_figures_came_from_once_any_call_was_not_the_clis_own()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-30), Subject = new ReviewSubject { Repo = "acme/w" },
            Iterations = [iteration],
            Nodes =
            [
                Node("correctness", 1, "gateway-strong", 3.15m, ReviewModelPricing.PriceTable),
                Node("style", 2, "gpt-5.6-codex", 0m, ReviewModelPricing.Unpriced),
                Node("security", 3, "claude-sonnet", 0.4m, ReviewModelPricing.Cli),
            ],
        };
        var display = new ReviewCostDisplay(ReviewCostDisplay.Footer, "$", ReviewCostDisplay.Compact);

        var usage = ReviewRunUsage.From(run, iteration, now);
        usage.Footer(display, "publish", 1, null).ShouldContain(" · priced: 1 price table, 1 CLI, 1 unpriced · 30s since start");

        run.Nodes.RemoveAt(0);
        run.Nodes.RemoveAt(0);
        // GitHub #152 follow-up: the CLI's own figure is a table too (its built-in one, which differs by CLI version), so the line
        // says so once any call recorded its source; a run with none recorded keeps the line it had.
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldContain(" · priced: 1 CLI · 30s since start");
        run.Nodes[0].CostSource = null;
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null)
            .ShouldNotContain("priced:", Case.Sensitive, "no call recorded where its cost came from: the line is what it was");
    }

    // ---- GitHub #152 follow-up: Claude models priced from modelUsage too, the table named, a switch to trust the CLI ----

    // The same Opus call through the gateway, as Claude Code 2.1.261 reported it: its built-in table priced Opus at $5 / $0.50 /
    // $6.25 / $25 per million (input, cache read, cache write, output) and a background Haiku call by its dated id.
    private const string ClaudeOpusResult = """
        {"type":"result","is_error":false,"result":"@abf 1 review-findings/1.0\n=== end","total_cost_usd":6.525,
         "usage":{"input_tokens":200000,"cache_read_input_tokens":4000000,"cache_creation_input_tokens":300000,"output_tokens":60000},
         "modelUsage":{
           "claude-opus-4-6[1m]":{"inputTokens":200000,"outputTokens":60000,"cacheReadInputTokens":4000000,"cacheCreationInputTokens":300000,"costUSD":6.375},
           "claude-haiku-4-5-20251001":{"inputTokens":100000,"outputTokens":10000,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"costUSD":0.15}}}
        """;

    private static Dictionary<string, ReviewProviderPriceSettings> GatewayTable(bool trustCli = false) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = new ReviewProviderPriceSettings
            {
                Name = "gateway 2026-12",
                TrustCliCost = trustCli,
                Prices =
                {
                    ["claude-opus-4-6"] = new() { Input = 4m, Output = 20m, CacheRead = 0.2m, CacheWrite = 5m },
                    ["claude-haiku-4-5"] = new() { Input = 0.8m, Output = 4m, CacheRead = 0.08m, CacheWrite = 1m },
                },
            },
            ["codex-cli"] = new ReviewProviderPriceSettings { TrustCliCost = trustCli, Prices = { ["*"] = new() { Input = 1m, Output = 10m } } },
        };

    [Test]
    public void A_claude_model_the_cli_knows_is_priced_from_its_model_usage_at_the_gateway_table_and_the_table_is_named()
    {
        var answer = ClaudeCliProcess.Parse(0, ClaudeOpusResult.ReplaceLineEndings(" "), "") with { CliName = "claude-code", CliVersion = "2.1.261" };

        var priced = ReviewModelPricing.Price(GatewayTable(), ReviewCliProfiles.ClaudeCode, "opus", answer, null);

        // Opus: 200k x 4 + 4M x 0.2 + 300k x 5 + 60k x 20 = 0.8 + 0.8 + 1.5 + 1.2 = 4.3 (the CLI said 6.375: about 1.5x).
        // Haiku by its dated id: 100k x 0.8 + 10k x 4 = 0.08 + 0.04 = 0.12. The [1m] variant and the date suffix find the base rows.
        priced.ShouldBe(new ReviewPricedCost(4.42m, ReviewModelPricing.PriceTable, "gateway 2026-12"));
        priced.CostUsd.ShouldBeLessThan(answer.CostUsd, "the CLI's built-in table overstated the gateway's price");
    }

    [Test]
    public void Trust_cli_cost_keeps_the_clis_own_figure_named_by_its_version_and_still_prices_a_cli_that_reports_none()
    {
        var answer = ClaudeCliProcess.Parse(0, ClaudeOpusResult.ReplaceLineEndings(" "), "") with { CliName = "claude-code", CliVersion = "2.1.261" };

        ReviewModelPricing.Price(GatewayTable(trustCli: true), ReviewCliProfiles.ClaudeCode, "opus", answer, 0.5)
            .ShouldBe(new ReviewPricedCost(3.2625m, ReviewModelPricing.Cli, "claude-code 2.1.261"),
                "TrustCliCost: total_cost_usd, scaled by PriceMultiplier as before, priced by the CLI's own table");

        var codex = new ClaudeCliResult("x", "gpt-5.6-codex", 1000, 100, 0m) { Models = [new ClaudeCliModelUsage("gpt-5.6-codex", 1000, 100, 0, 0)] };
        ReviewModelPricing.Price(GatewayTable(trustCli: true), ReviewCliProfiles.Codex, "gpt-5.6-codex", codex, null)
            .ShouldBe(new ReviewPricedCost(0.002m, ReviewModelPricing.PriceTable, "codex-cli"), "Codex reports no cost: the table still prices it");
    }

    [Test]
    public async Task The_claude_cli_decision_and_completion_dialects_are_priced_from_the_table_and_say_which_table()
    {
        var answer = ClaudeCliProcess.Parse(0, """
            {"type":"result","is_error":false,"result":"{\"answers\":[{\"name\":\"risky\",\"value\":\"no\",\"p\":0.9}]}","total_cost_usd":0.3,
             "usage":{"input_tokens":100000,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":10000},
             "modelUsage":{"claude-haiku-4-5-20251001":{"inputTokens":100000,"outputTokens":10000,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"costUSD":0.3}}}
            """.ReplaceLineEndings(" "), "") with { CliName = "claude-code", CliVersion = "2.1.327" };
        var review = Options.Create(new ReviewSettings { Providers = GatewayTable() });
        var pricer = new ReviewCallPricer(review);
        var decisions = Options.Create(new ReviewDecisionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewDecisionProvider { Dialect = "claude-cli", Model = "haiku", CostBasis = "actual", PriceMultiplier = 0.5 } },
        });
        var completions = Options.Create(new ReviewCompletionSettings
        {
            Providers = { ["haiku-cli"] = new ReviewCompletionProvider { Dialect = "claude-cli", Model = "haiku", CostBasis = "actual", PriceMultiplier = 0.5 } },
        });
        var question = new DecisionRequest("state", [new DecisionQuestion("risky", DecisionQuestionKind.Noul, "Is it risky?", [])]);

        var decided = await new ClaudeCliDecisionModel(new AnsweringCli(answer), decisions, pricer)
            .DecideAsync(question, new DecisionOptions("haiku-cli", "haiku"), CancellationToken.None);
        var completed = await new ClaudeCliCompletionModel(new AnsweringCli(answer), completions, pricer)
            .CompleteAsync(new CompletionRequest("Summarise.", [], "text"), new CompletionOptions("haiku-cli"), CancellationToken.None);

        // 100k x 0.8 + 10k x 4 per million: 0.12, not the CLI's 0.3 (or 0.15 after the multiplier, which never scales the table).
        (decided.CostUsd, decided.CostSource, decided.CostTable).ShouldBe((0.12m, ReviewModelPricing.PriceTable, "gateway 2026-12"));
        (completed.CostUsd, completed.CostSource, completed.CostTable).ShouldBe((0.12m, ReviewModelPricing.PriceTable, "gateway 2026-12"));

        var unpriced = await new ClaudeCliCompletionModel(new AnsweringCli(answer), completions)
            .CompleteAsync(new CompletionRequest("Summarise.", [], "text"), new CompletionOptions("haiku-cli"), CancellationToken.None);
        (unpriced.CostUsd, unpriced.CostSource, unpriced.CostTable).ShouldBe((0.15m, (string?)null, (string?)null),
            "without a pricer the dialect records the CLI's scaled figure and no source, as before");

        var usage = NodeUsage.From(
        [
            new DecisionCall("c", 0, "haiku-cli", "OneShot", "claude-haiku-4-5", "ok", [], 1, 1, 0.12m, "actual", TimeSpan.Zero)
                { CostSource = decided.CostSource, CostTable = decided.CostTable },
            new DecisionCall("c", 1, "sonnet-cli", "OneShot", "claude-sonnet-4-6", "ok", [], 1, 1, 0.2m, "actual", TimeSpan.Zero)
                { CostSource = ReviewModelPricing.Cli, CostTable = "claude-code 2.1.327" },
        ], 0.32m);
        (usage.CostSource, usage.CostTable).ShouldBe((ReviewModelPricing.Mixed, "gateway 2026-12 + claude-code 2.1.327"),
            "a decision node records where its calls' cost came from and every table that priced them");
    }

    [Test]
    public void The_cost_line_and_the_eval_report_name_the_table_that_priced_each_call()
    {
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        var gateway = Node("correctness", 1, "claude-opus-4-6", 3.4m, ReviewModelPricing.PriceTable);
        gateway.CostTable = "gateway 2026-12";
        var second = Node("style", 2, "claude-opus-4-6", 0.6m, ReviewModelPricing.PriceTable);
        second.CostTable = "gateway 2026-12";
        var cli = Node("security", 3, "claude-opus-4-6", 5.1m, ReviewModelPricing.Cli);
        cli.CostTable = "claude-code 2.1.261";
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-30), Subject = new ReviewSubject { Repo = "acme/w" },
            Iterations = [iteration], Nodes = [gateway, second, cli],
        };
        var display = new ReviewCostDisplay(ReviewCostDisplay.Footer, "$", ReviewCostDisplay.Compact);

        // The table names are written as Markdown-safe literals, like every other configured or CLI-reported name in the line.
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldContain(
            $" · priced: 2 price table ({ReviewSummaryRenderer.Literal("gateway 2026-12")}), 1 CLI ({ReviewSummaryRenderer.Literal("claude-code 2.1.261")}) · 30s since start");

        var a = new ReviewEvalCaseScore("a", Guid.NewGuid(), "scored", [], 1, 0, 9.1m)
        {
            Pricing = [new("price-table", "gateway 2026-12", 2, 4m), new("cli", "claude-code 2.1.261", 1, 5.1m)],
        };
        var b = new ReviewEvalCaseScore("b", Guid.NewGuid(), "scored", [], 1, 0, 3.4m) { Pricing = [new("price-table", "gateway 2026-12", 1, 3.4m)] };
        var none = new ReviewEvalCaseScore("c", Guid.NewGuid(), "scored", [], 1, 0, 0m);
        a.PricedBy.ShouldBe("2 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261)");
        none.PricedBy.ShouldBeNull();

        var score = ReviewEvals.Summarise("e1", "suite", [a, b, none]);
        score.Pricing.ShouldNotBeNull().ShouldBe(
        [
            new ReviewPricedCalls("cli", "claude-code 2.1.261", 1, 5.1m),
            new ReviewPricedCalls("price-table", "gateway 2026-12", 3, 7.4m),
        ]);
        score.PricedBy.ShouldBe("3 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261)");
    }

    [Test]
    public void A_row_matches_a_claude_model_by_its_base_id_but_not_a_different_model_sharing_a_prefix()
    {
        var table = new ReviewProviderPriceSettings { Prices = { ["claude-haiku-4-5"] = new() { Input = 1m }, ["gpt-5"] = new() { Input = 2m } } };

        table.Find("claude-haiku-4-5-20251001").ShouldNotBeNull().Input.ShouldBe(1m);
        table.Find("claude-haiku-4-5[1m]").ShouldNotBeNull().Input.ShouldBe(1m);
        table.Find("claude-haiku-4-5@20251001").ShouldNotBeNull().Input.ShouldBe(1m);
        table.Find("gpt-5-mini").ShouldBeNull("only a date, a bracketed variant or an @ version is stripped");
        table.Find("claude-haiku-4-5-2025").ShouldBeNull();
        table.Label("claude-cli").ShouldBe("claude-cli");
        new ReviewProviderPriceSettings { Name = " gateway 2026-12 " }.Label("claude-cli").ShouldBe("gateway 2026-12");
    }

    [Test]
    public void The_switch_and_the_table_name_bind_from_review_providers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Providers:claude-cli:Name"] = "gateway 2026-12",
            ["Review:Providers:claude-cli:TrustCliCost"] = "true",
            ["Review:Providers:claude-cli:Prices:claude-opus-4-6:Input"] = "4",
        }).Build();
        var settings = new ReviewSettings();
        configuration.GetSection(ReviewSettings.SectionName).Bind(settings);

        var table = settings.Providers["claude-cli"];
        (table.Name, table.TrustCliCost).ShouldBe(("gateway 2026-12", true));
        new ReviewSettings().Providers.ShouldBeEmpty("no table: every call keeps the CLI's own figure, as before");
    }

    [Test]
    public void Two_attempts_priced_differently_are_mixed()
    {
        ReviewModelPricing.Combine(null, "cli").ShouldBe("cli");
        ReviewModelPricing.Combine("price-table", null).ShouldBe("price-table");
        ReviewModelPricing.Combine("cli", "cli").ShouldBe("cli");
        ReviewModelPricing.Combine("cli", "price-table").ShouldBe(ReviewModelPricing.Mixed);
    }

    private static ReviewNodeExecution Node(string group, int sequence, string model, decimal cost, string source) => new()
    {
        Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group, Iteration = 1, Sequence = sequence, Kind = ReviewNodeKind.Agent,
        Status = ReviewNodeStatus.Succeeded, Provider = "claude-cli", Model = model, Transport = ReviewTransport.OneShot,
        InputTokens = 1000, OutputTokens = 100, CostUsd = cost, CostBasis = "actual", CostSource = source,
    };

    private static async Task<ReviewAgentUsage> RunReviewerAsync(ClaudeCliResult answer, ReviewAgentSettings agents, ReviewSettings? review)
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-pricing-tests", Guid.NewGuid().ToString("N"));
        using var runner = new CliReviewAgentRunner(new AnsweringCli(answer), new NoCheckout(), Options.Create(agents), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, review: review is null ? null : Options.Create(review));
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "correctness", "## Diff\n+ x", "abcdef0123456789", ["SEED-0001"],
            "acme/widgets", 7, new string('b', 40), 1, Tier: "standard");

        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return done.Usage.ShouldNotBeNull();
    }

    private sealed class AnsweringCli(ClaudeCliResult answer) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct) => Task.FromResult(answer);
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row or mirror: the reviewer runs with the pack alone");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
