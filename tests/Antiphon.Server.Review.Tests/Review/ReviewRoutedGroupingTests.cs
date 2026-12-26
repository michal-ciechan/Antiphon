using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #153: routing checks to a cheaper reviewer tier (#143) must not add reviewer groups. The absorb and merge groupings
/// (a policy option; split stays the default), the projected group plan with estimated cost from the #152 price table, the chain
/// route's fallback to a reviewer tier when the chain gives no usable answer (with the #104 answer trace and #151 reasons), and
/// the per-group record (routed-from categories, model, cost). Pure: no model call, no process, no database.
/// </summary>
[Category("Unit")]
public class ReviewRoutedGroupingTests
{
    private static readonly IReadOnlyList<ReviewCheck> Checks =
    [
        Check("C1", "csharp", ReviewSeverity.Minor), Check("C2", "csharp", ReviewSeverity.Major),
        Check("T1", "tests", ReviewSeverity.Minor), Check("T2", "tests", ReviewSeverity.Major),
        Check("S1", "security", ReviewSeverity.Minor, "security"),
    ];

    private static readonly Dictionary<string, ReviewModelRoute> CheapTests = new(StringComparer.OrdinalIgnoreCase)
    {
        ["T1"] = new("tier", "cheap", "category"),
        ["T2"] = new("tier", "cheap", "category"),
        ["S1"] = new("tier", "cheap", "category"),
    };

    [Test]
    public void Split_stays_the_default_and_adds_a_group_per_routed_category_combination()
    {
        ReviewGrouping.Group(Checks, ["security"], 10_000).Select(g => g.Key).ShouldBe(["security", "csharp+tests"], "no routes");

        var split = ReviewGrouping.Group(Checks, ["security"], 10_000, routes: CheapTests);

        split.Select(g => (g.Key, g.Tier)).ShouldBe([("csharp", "deep"), ("security@cheap", "cheap"), ("tests@cheap", "cheap")]);
        split.Select(g => g.Key).ShouldBe(ReviewGrouping.Group(Checks, ["security"], 10_000, routes: CheapTests, routedGrouping: "split").Select(g => g.Key));
        split[0].RoutedFrom.ShouldBeNull();
        split[2].RoutedFrom.ShouldBe(["tests"]);
    }

    [Test]
    public void Absorb_keeps_tier_routed_checks_in_the_groups_they_would_join_and_a_route_only_raises_a_group()
    {
        var absorbed = ReviewGrouping.Group(Checks, ["security"], 10_000, routes: CheapTests, routedGrouping: ReviewRoutedGrouping.Absorb);

        absorbed.Select(g => g.Key).ShouldBe(["security", "csharp+tests"], "the same reviewers as with no routes");
        absorbed[0].ShouldSatisfyAllConditions(
            g => g.Tier.ShouldBe("cheap", "every check in it was routed cheap"),
            g => g.Route.ShouldBe(new ReviewModelRoute("tier", "cheap", "category")),
            g => g.RoutedFrom.ShouldBe(["security"]));
        absorbed[1].ShouldSatisfyAllConditions(
            g => g.Tier.ShouldBe("deep", "C2 is major and not routed: the cheap route never lowers its group"),
            g => g.Route!.IsSeverity.ShouldBeTrue(),
            g => g.RoutedFrom.ShouldBe(["tests"]));

        var raised = ReviewGrouping.Group([Check("C1", "csharp", ReviewSeverity.Minor), Check("D1", "docs", ReviewSeverity.Minor)], [], 10_000,
            routes: new Dictionary<string, ReviewModelRoute> { ["D1"] = new("tier", "deep", "check") }, routedGrouping: "ABSORB");
        raised.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            g => g.Key.ShouldBe("csharp+docs"),
            g => g.Tier.ShouldBe("deep", "a route to a more capable tier raises the group"),
            g => g.Route.ShouldBe(new ReviewModelRoute("tier", "deep", "check")));

        var perCheck = ReviewGrouping.PerCheck(absorbed, Checks, CheapTests);
        perCheck.Single(g => g.Key == "check-t2").ShouldSatisfyAllConditions(
            g => g.Tier.ShouldBe("cheap", "per check, an absorbed check keeps its own route"), g => g.RoutedFrom.ShouldBe(["tests"]));
        perCheck.Single(g => g.Key == "check-c1").Tier.ShouldBe("standard");
    }

    [Test]
    public void Merge_puts_every_check_routed_to_one_model_into_one_reviewer()
    {
        var merged = ReviewGrouping.Group(Checks, ["security"], 10_000, routes: CheapTests, routedGrouping: ReviewRoutedGrouping.Merge);

        merged.Select(g => (g.Key, string.Join(",", g.CheckIds), g.Tier, g.Bypass)).ShouldBe(
        [
            ("csharp", "C1,C2", "deep", false),
            ("routed@cheap", "S1,T1,T2", "cheap", false),
        ]);
        merged[1].RoutedFrom.ShouldBe(["security", "tests"]);

        var tight = ReviewGrouping.Group(Checks, ["security"], ReviewGrouping.Tokens(Checks[0]) * 2, routes: CheapTests, routedGrouping: "merge");
        tight.Where(g => g.Key.EndsWith("@cheap", StringComparison.Ordinal)).Select(g => g.Key).ShouldBe(["routed@cheap", "routed-2@cheap"],
            "still split by the token budget");
    }

    [Test]
    public void C2338_Replica_keys_fit_the_stored_key_limit_and_keep_group_policy()
    {
        var key = new string('a', 200);
        var source = new ReviewGroup(key, ["R1"], true, "deep", 42) { RoutedFrom = ["security"] };
        var chain = new ReviewGroup("chain", ["C1"], false, "deep", 7)
        {
            Route = new("chain", "completion", "check"),
        };
        var counts = new Dictionary<string, int> { ["deep"] = 3 };

        var expanded = ReviewGrouping.ExpandReviewerCounts([source, chain], counts);

        expanded.Count.ShouldBe(4);
        expanded[0].ShouldBeSameAs(source);
        expanded[3].ShouldBeSameAs(chain);
        expanded.Select(group => group.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(4);
        expanded.Skip(1).Take(2).ShouldAllBe(group => group.Key.Length <= 200 && group.SettingsGroupKey == key
            && group.Bypass && group.Tokens == 42 && group.CheckIds.Single() == "R1" && group.RoutedFrom!.Single() == "security");
        expanded.Select(group => group.Key).ShouldBe(ReviewGrouping.ExpandReviewerCounts([source, chain], counts).Select(group => group.Key));
        var stored = ReviewWalk.Output<GroupOutput>(new ReviewNodeExecution { OutputJson = ReviewWalk.ToJson(new GroupOutput(expanded)) })
            .ShouldNotBeNull();
        stored.Groups.Select(group => group.SettingsGroupKey).ShouldBe([key, key, key, "chain"]);

        var shadowKey = ReviewGroup.ShadowPrefix + new string('b', key.Length - ReviewGroup.ShadowPrefix.Length);
        var shadow = source with { Key = shadowKey, Shadow = true };
        ReviewGrouping.ExpandReviewerCounts([shadow], counts).ShouldAllBe(group => group.Shadow
            && group.Key.StartsWith(ReviewGroup.ShadowPrefix, StringComparison.Ordinal) && group.Key.Length <= 200);
    }

    [Test]
    public void The_group_plan_prices_each_grouping_from_the_price_table_and_leaves_an_unpriced_model_unknown()
    {
        var checks = new[] { Check("C1", "csharp", ReviewSeverity.Minor), Check("C2", "csharp", ReviewSeverity.Minor), Check("T1", "tests", ReviewSeverity.Minor) };
        var reviewers = new ReviewReviewerSettings { Categories = { ["tests"] = new() { Tier = "cheap" } } };
        var agents = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var prices = new Dictionary<string, ReviewProviderPriceSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = new() { Prices = { [ReviewAgentCliSettings.PinnedModels.Cheap] = new() { Input = 1m, Output = 5m }, [ReviewAgentCliSettings.PinnedModels.Standard] = new() { Input = 3m, Output = 15m } } },
        };
        var request = new ReviewGroupPlanRequest(PrefixTokens: 1_000, OutputTokens: 100);
        var tokens = ReviewGrouping.Tokens(checks[0]);

        var plan = ReviewGroupPlanner.Plan(checks, request, new ReviewPolicySettings(), reviewers, agents, prices, null);

        plan.EffectiveGrouping.ShouldBe("split");
        (plan.Checks, plan.RoutedChecks, plan.Transport).ShouldBe((3, 1, "cli"));
        plan.Problems.ShouldBeEmpty();
        var split = plan.Plans.Single(p => p.Grouping == "split");
        split.Effective.ShouldBeTrue();
        split.Groups.Select(g => (g.Key, g.Model, g.EstimatedCostUsd)).ShouldBe(
        [
            ("csharp", ReviewAgentCliSettings.PinnedModels.Standard, ((1_000 + 2 * tokens) * 3m + 100 * 15m) / 1_000_000m),
            ("tests@cheap", ReviewAgentCliSettings.PinnedModels.Cheap, ((1_000 + tokens) * 1m + 100 * 5m) / 1_000_000m),
        ]);
        split.Groups[1].ShouldSatisfyAllConditions(
            g => g.PriceSource.ShouldBe("price table claude-cli:" + ReviewAgentCliSettings.PinnedModels.Cheap), g => g.RoutedFrom.ShouldBe(["tests"]), g => g.Route.ShouldBe("tier cheap from category"));
        split.EstimatedCostUsd.ShouldBe(split.Groups.Sum(g => g.EstimatedCostUsd!.Value));

        var absorb = plan.Plans.Single(p => p.Grouping == "absorb");
        absorb.Reviewers.ShouldBe(1, "absorb keeps the routed check in the existing reviewer");
        absorb.Groups[0].ShouldSatisfyAllConditions(g => g.Key.ShouldBe("csharp+tests"), g => g.Model.ShouldBe(ReviewAgentCliSettings.PinnedModels.Standard));
        absorb.EstimatedCostUsd.ShouldBe(((1_000 + 3 * tokens) * 3m + 100 * 15m) / 1_000_000m);

        var delegation = ReviewGroupPlanner.Plan(checks, request, new ReviewPolicySettings { RoutedGrouping = "merge" }, reviewers, new ReviewAgentSettings(),
            prices, null);
        delegation.EffectiveGrouping.ShouldBe("merge");
        var unpriced = delegation.Plans.Single(p => p.Effective);
        (unpriced.EstimatedCostUsd, unpriced.UnpricedGroups).ShouldBe(((decimal?)null, 2), "no price row covers a delegation reviewer: unknown, not guessed");
        unpriced.Groups[1].Model.ShouldBe("ClaudeCode Low");
    }

    [Test]
    public async Task A_chain_route_with_a_fallback_tier_hands_an_unparseable_answer_to_that_tier_and_traces_why()
    {
        var model = new ScriptedModel(new() { ["cheap-http"] = "not a findings document" });
        var inner = new RecordingRunner(ReviewAgentResult.Completed(Valid, new ReviewAgentUsage("claude-cli", "claude-opus", ReviewTransport.OneShot, 100, 20, 0.05m,
            "actual")));
        var runner = new ChainReviewAgentRunner(inner, Chain(model, "cheap-http"), new ReviewAgentSettings());

        var outcome = await runner.RunTracedAsync(Request() with { ChainFallbackTier = "deep" }, CancellationToken.None);

        outcome.Result.Text.ShouldBe(Valid);
        inner.Requests.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            r => r.Chain.ShouldBeNull(), r => r.Tier.ShouldBe("deep"), r => r.ChainFallbackTier.ShouldBeNull());
        outcome.Result.Usage.ShouldNotBeNull().ShouldSatisfyAllConditions(
            u => u.CostUsd.ShouldBe(0.051m, "the chain's paid call stays in the reviewer's cost"), u => u.Model.ShouldBe("claude-opus"),
            u => u.InputTokens.ShouldBe(110));
        var trace = outcome.Trace.ShouldNotBeNull();
        trace.FallbackTier.ShouldBe("deep");
        trace.FallbackReason.ShouldStartWith("completion chain 'completions-cheap' gave no usable answer: not a review-findings/1 document");
        trace.Calls.ShouldHaveSingleItem().ShouldSatisfyAllConditions(c => c.Outcome.ShouldBe("SchemaFailure"), c => c.Reason.ShouldNotBeNull());
        var answer = trace.Answers.ShouldHaveSingleItem();
        answer.ShouldSatisfyAllConditions(a => a.Escalated.ShouldBeTrue(), a => a.Provider.ShouldBe("claude-cli"), a => a.Model.ShouldBe("claude-opus"));
        answer.Escalations.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.FromProvider.ShouldBe("cheap-http"), e => e.ToProvider.ShouldBe("reviewer tier deep"),
            e => e.Reason!.ShouldStartWith("not a review-findings/1 document"));

        var polled = await runner.RunTracedAsync(Request() with { ChainFallbackTier = "deep", Handle = "task-1" }, CancellationToken.None);
        polled.Trace.ShouldBeNull();
        model.Calls.ShouldBe(1, "a reviewer handle means the fallback is running: the chain is not asked again");
        inner.Requests[^1].Tier.ShouldBe("deep");

        var failed = await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(Request(), CancellationToken.None));
        failed.Message.ShouldContain("completion chain 'completions-cheap' gave no answer", Case.Sensitive, "no fallback: the reviewer fails, as before");
        failed.Message.ShouldContain("not a review-findings/1 document");
    }

    [Test]
    public async Task A_later_chain_entry_answering_is_traced_with_the_reason_the_first_was_not_used()
    {
        var model = new ScriptedModel(new() { ["cheap-http"] = "garbage", ["strong-http"] = Valid });
        var runner = new ChainReviewAgentRunner(new RecordingRunner(ReviewAgentResult.Pending("unused")), Chain(model, "cheap-http", "strong-http"),
            new ReviewAgentSettings());

        var outcome = await runner.RunTracedAsync(Request() with { ChainFallbackTier = "deep" }, CancellationToken.None);

        outcome.Result.Text.ShouldBe(Valid);
        outcome.Result.Usage!.Provider.ShouldBe("strong-http");
        var trace = outcome.Trace.ShouldNotBeNull();
        trace.FallbackTier.ShouldBeNull();
        trace.Answers.ShouldHaveSingleItem().Escalations.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.FromProvider.ShouldBe("cheap-http"), e => e.ToProvider.ShouldBe("strong-http"));
    }

    [Test]
    public void A_chain_fallback_comes_from_front_matter_a_route_row_or_the_section_and_must_name_a_tier()
    {
        var parsed = ReviewCheckParser.Parse(CheckFile("model: { chain: completions-cheap, fallback: Deep }"), "checks/style/CHK-0001.md", "style");
        parsed.Errors.ShouldBeEmpty();
        parsed.Check!.Model.ShouldBe(ReviewModelChoice.Chain("completions-cheap") with { Fallback = "deep" });
        ReviewCheckParser.Parse(CheckFile("model: { tier: cheap, fallback: deep }"), "checks/style/CHK-0001.md", "style").Errors
            .ShouldHaveSingleItem().ShouldContain("'model: { fallback: ... }' needs a chain");

        var settings = new ReviewReviewerSettings
        {
            ChainFallback = "standard",
            Categories = { ["style"] = new() { Chain = "completions-cheap" }, ["naming"] = new() { Chain = "completions-cheap", Fallback = "deep" } },
        };
        ReviewModelRouting.Resolve(Check("A", "style"), settings)!.Fallback.ShouldBe("standard");
        ReviewModelRouting.Resolve(Check("B", "naming"), settings)!.ShouldSatisfyAllConditions(
            r => r.Fallback.ShouldBe("deep"), r => r.Describe().ShouldBe("chain completions-cheap from category, fallback tier deep"));
        ReviewModelRouting.Resolve(parsed.Check, settings)!.Fallback.ShouldBe("deep", "front matter wins");

        var routes = new Dictionary<string, ReviewModelRoute> { ["A"] = new("chain", "c", "category") { Fallback = "huge" } };
        ReviewModelRouting.Problems(routes, [Check("A", "style")], new ReviewAgentSettings(), null).ShouldHaveSingleItem()
            .ShouldContain("fallback tier 'huge' of chain 'c' is not a configured tier");

        var bad = new ReviewReviewerSettings { ChainFallback = "huge", Categories = { ["x"] = new() { Tier = "cheap", Fallback = "deep" } } };
        ReviewReviewerSettingsValidator.Problems(bad, new ReviewAgentSettings()).ShouldBe(
        [
            "Review:Reviewers:ChainFallback 'huge' is not a configured tier; use one of cheap, standard, deep (Review:Agents:Tiers).",
            "Review:Reviewers:Categories:x:Fallback is set without a Chain; only a chain route can fall back to a tier.",
        ]);
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
            {
                RoutedGrouping = "pack",
                Repos = { ["acme/*"] = new() { RoutedGrouping = "absorb" } },
            })
            .ShouldHaveSingleItem().ShouldBe("Review:Policy:RoutedGrouping 'pack' is not split, absorb, merge.");
        new ReviewPolicySettings { Repos = { ["acme/*"] = new() { RoutedGrouping = "absorb" } } }.ForRepo("acme/w").Policy.RoutedGrouping.ShouldBe("absorb");
    }

    [Test]
    public void The_fan_out_records_each_groups_routed_from_categories_model_cost_and_chain_fallback()
    {
        var group = new ReviewGroup("naming@chain-completions-cheap", ["N1", "N2"], false, "standard", 10)
        {
            Route = new ReviewModelRoute("chain", "completions-cheap", "category") { Fallback = "deep" },
            RoutedFrom = ["naming"],
        };
        var model = ReviewerModel.For(group, new ReviewAgentSettings(), null, "acme/w")
            with { ChainFallback = "tier deep", ChainFallbackReason = "completion chain 'completions-cheap' gave no usable answer: x" };
        model.RoutedFrom.ShouldBe(["naming"]);
        model.Describe().ShouldBe("chain completions-cheap from category; routed from naming; chain fell back to tier deep "
            + "(completion chain 'completions-cheap' gave no usable answer: x)");
        var child = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group.Key, Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Succeeded,
            Model = "claude-opus", CostUsd = 0.051m, OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { Model = model }),
        };

        var record = ReviewReviewSteps.GroupRecord(group, child, new ReviewAgentSettings(), null, "acme/w");

        record.ShouldBe(new ReviewGroupRecord(group.Key, 2, group.RoutedFrom, "chain completions-cheap from category, fallback tier deep", null,
            "claude-opus", 0.051m, "Succeeded") { ChainFallback = "tier deep" });
        ReviewRunUsage.ReviewerText(new ReviewReviewerUsage(group.Key, "claude-opus", model))
            .ShouldContain("routed from naming, chain fell back to tier deep)");
    }

    private const string Valid = "@abf 1 review-findings/1.0\n=== checks\nS1 pass\n=== end\n";

    private static ReviewAgentRequest Request() => new(Guid.NewGuid(), 1, 1, "style@chain-completions-cheap", "the pack", "hash", ["S1"], "acme/w", 7,
        "abc", 1, Tier: "standard", Chain: "completions-cheap");

    private static CompletionChain Chain(ScriptedModel model, params string[] providers)
    {
        var settings = new ReviewCompletionSettings();
        foreach (var provider in providers)
            settings.Providers[provider] = new ReviewCompletionProvider { Dialect = "scripted", Model = provider + "-model" };
        settings.Chains["completions-cheap"] = providers.Select(p => new ReviewDecisionChainEntry { Provider = p }).ToList();
        return new CompletionChain([model], Options.Create(settings), NullLogger<CompletionChain>.Instance);
    }

    private static string CheckFile(string model) => $"""
        ---
        id: CHK-0001
        title: Final newline
        severity: minor
        {model}
        ---
        # @model: Prompt
        Look.
        """;

    private static ReviewCheck Check(string id, string category, ReviewSeverity severity = ReviewSeverity.Minor, string? flag = null) =>
        new(id, $"Check {id}", category, severity, flag is null ? [] : [flag], "active", false, ReviewCheckTriggers.None, [],
            [new ReviewCheckSection("model", "Prompt", new string('x', 40))], "", id);

    private sealed class RecordingRunner(ReviewAgentResult result) : IReviewAgentRunner
    {
        public List<ReviewAgentRequest> Requests { get; } = [];

        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(result);
        }
    }

    private sealed class ScriptedModel(Dictionary<string, string> answers) : ICompletionModel
    {
        public int Calls { get; private set; }

        public bool Serves(string dialect) => dialect == "scripted";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new CompletionResult(answers[options.ProviderId], new DecisionUsage(10, 5), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model + "-1")));
        }
    }
}
