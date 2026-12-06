using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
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
        priced.ShouldBe(new ReviewPricedCost(0.0315m, ReviewModelPricing.PriceTable));
        ReviewModelPricing.Price(Table("claude-cli", "another-model", price), ReviewCliProfiles.ClaudeCode, "x", answer, 0.5)
            .ShouldBe(new ReviewPricedCost(0.40625m, ReviewModelPricing.Cli), "no row for the model: the CLI figure, scaled as before");
        ReviewModelPricing.Price(null, ReviewCliProfiles.ClaudeCode, "x", answer, null)
            .ShouldBe(new ReviewPricedCost(0.8125m, ReviewModelPricing.Cli), "no price table at all is today's behaviour");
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
            .ShouldBe(new ReviewPricedCost(3.25m, ReviewModelPricing.Mixed), "opus by the requested row (2 + 1), haiku keeps the CLI's 0.25");

        requested["claude-cli"].Prices["*"] = new ReviewModelPrice { Input = 1m, Output = 5m };
        ReviewModelPricing.Price(requested, ReviewCliProfiles.ClaudeCode, "opus", answer, null)
            .ShouldBe(new ReviewPricedCost(3.015m, ReviewModelPricing.PriceTable), "the * row prices haiku: 0.01 + 0.005");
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
            .ShouldBe(new ReviewPricedCost(0.0105558m, ReviewModelPricing.PriceTable), "3135 x 1 + 600 x 10 + 14208 x 0.1, per million");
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
            // GitHub #162: the token split also records the prompt cache's part.
            CacheReadTokens = 0, CacheWriteTokens = 0, UncachedInputTokens = 1_000_000,
        });
        (await RunReviewerAsync(answer, agents, null)).ShouldBe(usage with { CostUsd = 30m, CostSource = ReviewModelPricing.Cli },
            "without a price table the CLI's figure is kept and recorded as such");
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
        usage.Footer(display, "publish", 1, null).ShouldContain(" · priced: 1 price table, 1 CLI, 1 unpriced · round 1");

        run.Nodes.RemoveAt(0);
        run.Nodes.RemoveAt(0);
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null)
            .ShouldNotContain("priced:", Case.Sensitive, "every figure is the CLI's own: the line is what it was");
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
