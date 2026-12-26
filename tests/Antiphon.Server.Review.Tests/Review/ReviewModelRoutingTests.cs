using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #143 (and #142's per-check model tier): a check, its folder or its category chooses the reviewer model (a named
/// tier, a completion chain or a CLI profile). The front matter parse, the precedence (check, folder, category, severity),
/// grouping that never mixes models, named tiers with the fallback to a more capable tier, the reviewer header and the
/// model recorded per group in the cost line. Pure: no model call, no process.
/// </summary>
[Category("Unit")]
public class ReviewModelRoutingTests
{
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

    [Test]
    [Arguments("model: { tier: cheap }", "tier", "cheap")]
    [Arguments("model: { tier: CHEAP }", "tier", "cheap")]
    [Arguments("model: { chain: completions-cheap }", "chain", "completions-cheap")]
    [Arguments("model:\n  profile: Codex", "profile", "codex")]
    public void A_model_block_names_exactly_one_tier_chain_or_profile(string block, string kind, string name)
    {
        var result = ReviewCheckParser.Parse(CheckFile(block), "checks/style/CHK-0001.md", "style");

        result.Errors.ShouldBeEmpty();
        result.Check.ShouldNotBeNull().Model.ShouldBe(new ReviewModelChoice(kind, name));
        ReviewCheckParser.Parse(CheckFile(""), "checks/style/CHK-0001.md", "style").Check.ShouldNotBeNull().Model
            .ShouldBeNull("no model block: the folder, category or severity rule decides");
    }

    [Test]
    [Arguments("model: cheap", "'model' must be a mapping with exactly one of tier, chain or profile")]
    [Arguments("model: { tier: cheap, chain: completions-cheap }", "'model' names tier and chain")]
    [Arguments("model: { level: low }", "'model' has unknown key(s) 'level'")]
    [Arguments("model: { tier: cheap, effort: low }", "'model' has unknown key(s) 'effort'")]
    [Arguments("model: {}", "'model' must be a mapping with exactly one")]
    [Arguments("model: { tier: '' }", "'model: { tier: ... }' must name a tier")]
    [Arguments("model: { chain: 'a b' }", "'model: { chain: ... }' must name a chain")]
    [Arguments("model: { profile: gemini }", "'model: { profile: gemini }' is not a built-in CLI profile")]
    public void A_bad_model_block_is_a_parse_error_that_names_the_file(string block, string error)
    {
        var result = ReviewCheckParser.Parse(CheckFile(block), "checks/style/CHK-0001.md", "style");

        result.Check.ShouldBeNull();
        result.Errors.ShouldHaveSingleItem().ShouldStartWith("checks/style/CHK-0001.md: ");
        result.Errors[0].ShouldContain(error);
    }

    [Test]
    public void Front_matter_wins_then_the_most_specific_folder_then_the_category_then_severity()
    {
        var settings = new ReviewReviewerSettings
        {
            Categories = { ["style"] = new() { Tier = "standard" }, ["naming"] = new() { Profile = "codex" } },
            Paths =
            {
                ["imported/**"] = new() { Chain = "completions-cheap" },
                ["imported/style"] = new() { Tier = "cheap" },
            },
        };

        ReviewModelRouting.Resolve(Check("A", "style", source: ".antiphon/review/checks/imported/style/A.md") with
            { Model = ReviewModelChoice.Tier("deep") }, settings)
            .ShouldBe(new ReviewModelRoute("tier", "deep", "check"));
        ReviewModelRouting.Resolve(Check("B", "style", source: ".antiphon/review/checks/imported/style/B.md"), settings)
            .ShouldBe(new ReviewModelRoute("tier", "cheap", "folder"), "the literal folder is more specific than imported/**");
        ReviewModelRouting.Resolve(Check("C", "naming", source: "instance:imported/naming/C.md"), settings)
            .ShouldBe(new ReviewModelRoute("chain", "completions-cheap", "folder"));
        ReviewModelRouting.Resolve(Check("D", "naming", source: "seed:naming/D.md"), settings)
            .ShouldBe(new ReviewModelRoute("profile", "codex", "category"));
        ReviewModelRouting.Resolve(Check("E", "security", source: "seed:security/E.md"), settings)
            .ShouldBeNull("no row: the severity rule");
        ReviewModelRouting.Resolve(Check("F", "style", source: "seed:other/F.md"), null).ShouldBeNull();
    }

    [Test]
    public void A_check_folder_is_relative_to_its_checks_root_in_every_layer_and_globs_match_folders()
    {
        ReviewModelRouting.FolderOf(Check("A", "x", source: ".antiphon/review/checks/style/imported/A.md")).ShouldBe("style/imported");
        ReviewModelRouting.FolderOf(Check("A", "x", source: "instance:style/A.md")).ShouldBe("style");
        ReviewModelRouting.FolderOf(Check("A", "x", source: "seed:general/A.md")).ShouldBe("general");
        ReviewModelRouting.FolderOf(Check("A", "x", source: "source:acme@abc123:lint/yaml/A.md")).ShouldBe("lint/yaml");
        ReviewModelRouting.FolderOf(Check("A", "x", source: ".antiphon/review/checks/A.md")).ShouldBe("");

        ReviewModelRouting.GlobMatches("style/**", "style").ShouldBeTrue("a trailing /** covers the folder itself");
        ReviewModelRouting.GlobMatches("style/**", "style/a/b").ShouldBeTrue();
        ReviewModelRouting.GlobMatches("style/*", "style/a").ShouldBeTrue();
        ReviewModelRouting.GlobMatches("style/*", "style/a/b").ShouldBeFalse("* stays inside one folder name");
        ReviewModelRouting.GlobMatches("**/yaml", "lint/yaml").ShouldBeTrue();
        ReviewModelRouting.GlobMatches("styl?", "style").ShouldBeTrue();
        ReviewModelRouting.GlobMatches("Style", "style").ShouldBeFalse("case-sensitive, like repo paths");
    }

    [Test]
    public void Checks_with_different_models_never_share_a_group_and_the_group_records_its_route()
    {
        var checks = new[]
        {
            Check("S1", "style", ReviewSeverity.Minor), Check("S2", "style", ReviewSeverity.Major),
            Check("S3", "style", ReviewSeverity.Minor), Check("N1", "naming", ReviewSeverity.Minor),
            Check("N2", "naming", ReviewSeverity.Blocker),
        };
        var routes = new Dictionary<string, ReviewModelRoute>(StringComparer.OrdinalIgnoreCase)
        {
            ["S3"] = new("tier", "cheap", "check"),
            ["N1"] = new("tier", "cheap", "category"),
            ["N2"] = new("chain", "completions-cheap", "folder"),
        };

        var groups = ReviewGrouping.Group(checks, [], tokenBudget: 10_000, routes: routes);

        groups.Select(g => (g.Key, string.Join(",", g.CheckIds), g.Tier)).ShouldBe(
        [
            ("style", "S1,S2", "deep"),
            ("naming@chain-completions-cheap", "N2", "deep"),
            ("naming+style@cheap", "N1,S3", "cheap"),
        ]);
        groups[0].Route.ShouldBe(new ReviewModelRoute("tier", "deep", "severity"));
        groups[1].Route.ShouldBe(new ReviewModelRoute("chain", "completions-cheap", "folder"));
        groups[1].Chain.ShouldBe("completions-cheap");
        groups[2].Route.ShouldBe(new ReviewModelRoute("tier", "cheap", "check+category"), "one model, both sources recorded");
        groups.SelectMany(g => g.CheckIds).Order().ShouldBe(checks.Select(c => c.Id).Order());

        ReviewGrouping.Group(checks, [], 10_000).Select(g => g.Key).ShouldBe(["naming+style"],
            "with no routes the keys and groups are what they always were");

        var perCheck = ReviewGrouping.PerCheck(groups, checks);
        perCheck.Single(g => g.Key == "check-s3").ShouldSatisfyAllConditions(
            g => g.Tier.ShouldBe("cheap"), g => g.Route!.Source.ShouldBe("check+category"));
        perCheck.Single(g => g.Key == "check-s1").ShouldSatisfyAllConditions(
            g => g.Tier.ShouldBe("standard", "the severity rule is per check"), g => g.Route!.IsSeverity.ShouldBeTrue());
    }

    [Test]
    public void A_bypass_or_own_group_check_on_a_chosen_model_splits_from_its_category_group()
    {
        var checks = new[]
        {
            Check("X1", "security", ReviewSeverity.Major, "security"), Check("X2", "security", ReviewSeverity.Minor, "security"),
            Check("O1", "style", ReviewSeverity.Minor) with { OwnGroup = true },
        };
        var routes = new Dictionary<string, ReviewModelRoute> { ["X2"] = new("profile", "codex", "check"), ["O1"] = new("tier", "cheap", "check") };

        var groups = ReviewGrouping.Group(checks, ["security"], 10_000, routes: routes);

        groups.Select(g => (g.Key, g.Bypass, g.Tier)).ShouldBe(
        [
            ("security", true, "deep"),
            ("security@profile-codex", true, "standard"),
            ("o1@cheap", false, "cheap"),
        ]);
        groups[1].Profile.ShouldBe("codex");
    }

    [Test]
    public void An_unknown_tier_or_an_unconfigured_chain_is_a_clear_configuration_error()
    {
        var checks = new[] { Check("A", "style", source: "seed:style/A.md"), Check("B", "style"), Check("C", "style") };
        var routes = new Dictionary<string, ReviewModelRoute>
        {
            ["A"] = new("tier", "tiny", "check"),
            ["B"] = new("chain", "missing", "folder"),
            ["C"] = new("tier", "cheap", "category"),
        };

        var problems = ReviewModelRouting.Problems(routes, checks, new ReviewAgentSettings(), chain => chain == "completions-cheap");

        problems.ShouldBe([
            "A (seed:style/A.md): model tier 'tiny' (from its front matter) is not a configured tier; use one of cheap, standard, deep or add it to Review:Agents:Tiers.",
            "B (B): model chain 'missing' (from Review:Reviewers:Paths) is not configured in Review:Completions:Chains.",
        ]);
        ReviewModelRouting.Problems(routes, checks, new ReviewAgentSettings { Tiers = ["tiny", "cheap", "standard", "deep"] }, null)
            .ShouldBeEmpty("a listed tier is known; with no chain registry the chain is checked when the reviewer starts");
    }

    [Test]
    public void Named_tiers_map_per_delegation_level_and_per_cli_profile_and_fall_back_to_the_nearest_more_capable_tier()
    {
        var settings = new ReviewAgentSettings();
        settings.EffectiveTiers.ShouldBe(["cheap", "standard", "deep"]);
        settings.LevelFor("cheap").ShouldBe(AgentModelLevel.Low);
        settings.LevelFor("standard").ShouldBe(AgentModelLevel.Medium);
        settings.LevelFor("deep").ShouldBe(AgentModelLevel.High);
        settings.Cli.ModelFor(ReviewCliProfiles.ClaudeCode, "cheap").ShouldBe(ReviewAgentCliSettings.PinnedModels.Cheap);
        settings.CliModelFor(ReviewCliProfiles.ClaudeCode, "cheap").ShouldBe(new ReviewTierResolution<string>(ReviewAgentCliSettings.PinnedModels.Cheap, "cheap", "cheap"));

        settings.Cli.Profiles["codex"] = new ReviewCliProfileSettings { Models = { ["standard"] = "gpt-5.6", ["deep"] = "gpt-5.6-pro" } };
        var codex = settings.CliModelFor(ReviewCliProfiles.Codex, "cheap");
        codex.Value.ShouldBe("gpt-5.6");
        codex.FellBack.ShouldBeTrue();
        codex.FallbackNote.ShouldBe("cheap -> standard");
        settings.CliModelFor(ReviewCliProfiles.Codex, "deep").FellBack.ShouldBeFalse();
        settings.CliModelFor(ReviewCliProfiles.Grok, "cheap").ShouldBe(new ReviewTierResolution<string>("", null, "cheap"),
            "a profile with nothing configured uses the CLI's own default, as before");

        settings.Tiers = ["mini", "cheap", "standard", "deep", "frontier"];
        settings.Levels.Remove("cheap");
        var level = settings.ResolveLevel("mini");
        (level.Value, level.Tier, level.FallbackNote).ShouldBe((AgentModelLevel.Medium, "standard", "mini -> standard"));
        settings.ResolveLevel("frontier").ShouldBe(new ReviewTierResolution<AgentModelLevel>(AgentModelLevel.Medium, null, "frontier"),
            "no row at or above the tier: the default level");
        settings.CliModelFor(ReviewCliProfiles.ClaudeCode, "frontier").Value.ShouldBe(ReviewAgentCliSettings.PinnedModels.Standard, "the default model");
        settings.TierLadder("unlisted").ShouldBe(["unlisted"]);
        settings.TierLadder(null).ShouldBeEmpty();
    }

    [Test]
    public void Tiers_and_reviewer_rows_bind_from_configuration_and_bad_rows_stop_startup()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Agents:Tiers:0"] = "cheap",
            ["Review:Agents:Tiers:1"] = "deep",
            ["Review:Agents:Cli:Models:cheap"] = "claude-haiku-5-5",
            ["Review:Reviewers:Categories:style:Tier"] = "cheap",
            ["Review:Reviewers:Paths:imported/**:Chain"] = "completions-cheap",
        }).Build();
        var agents = configuration.GetSection(ReviewAgentSettings.SectionName).Get<ReviewAgentSettings>()!;
        var reviewers = configuration.GetSection(ReviewReviewerSettings.SectionName).Get<ReviewReviewerSettings>()!;

        agents.EffectiveTiers.ShouldBe(["cheap", "deep"], "a configured list replaces the default");
        agents.Cli.ModelFor("cheap").ShouldBe("claude-haiku-5-5");
        agents.Cli.ModelFor("deep").ShouldBe(ReviewAgentCliSettings.PinnedModels.Deep, "the defaults stay");
        reviewers.Categories["style"].Tier.ShouldBe("cheap");
        reviewers.Paths["imported/**"].Chain.ShouldBe("completions-cheap");
        new ReviewReviewerSettingsValidator(Options.Create(agents)).Validate(null, reviewers).Succeeded.ShouldBeTrue();

        var bad = new ReviewReviewerSettings
        {
            Categories =
            {
                ["a"] = new(),
                ["b"] = new() { Tier = "cheap", Profile = "codex" },
                ["c"] = new() { Tier = "standard" },
                ["d"] = new() { Profile = "gemini" },
            },
        };
        var problems = ReviewReviewerSettingsValidator.Problems(bad, agents);
        problems.Count.ShouldBe(4);
        problems[0].ShouldBe("Review:Reviewers:Categories:a: set exactly one of Tier, Chain or Profile.");
        problems[1].ShouldBe("Review:Reviewers:Categories:b: sets Tier and Profile; set exactly one of Tier, Chain or Profile.");
        problems[2].ShouldBe("Review:Reviewers:Categories:c:Tier 'standard' is not a configured tier; use one of cheap, deep (Review:Agents:Tiers).");
        problems[3].ShouldStartWith("Review:Reviewers:Categories:d:Profile: CLI profile 'gemini' is not a built-in profile");
    }

    [Test]
    public void A_chosen_profile_ranks_after_the_run_and_picks_the_delegation_kind_and_a_split_group_keeps_its_group_row()
    {
        var settings = new ReviewAgentSettings { Cli = { Profile = "claude-code", GroupProfiles = { ["security"] = "codex" } } };

        settings.CliProfileFor("claude-code", "style@profile-codex", "acme/w", "codex").ShouldBe(("claude-code", ReviewCliProfileSource.Run));
        settings.CliProfileFor(null, "style@profile-codex", "acme/w", "codex").ShouldBe(("codex", ReviewCliProfileSource.Model));
        settings.CliProfileFor(null, "security@cheap", "acme/w").ShouldBe(("codex", ReviewCliProfileSource.Group),
            "a group split off by its model keeps its base key's row");
        settings.KindFor("codex").ShouldBe(AgentKind.Codex);
        settings.KindFor(null).ShouldBe(AgentKind.ClaudeCode);

        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "style@profile-codex", "pack", "hash", ["S1"], "acme/w", 7, "abc", 1,
            Tier: "cheap", ModelProfile: "codex");
        var create = DelegationReviewAgentRunner.BuildCreateRequest(request, settings);
        (create.AgentKind, create.ModelLevel).ShouldBe((AgentKind.Codex, AgentModelLevel.Low));
    }

    [Test]
    public void The_reviewer_header_names_a_chosen_model_and_its_source_and_keeps_the_severity_text_byte_for_byte()
    {
        ReviewSelectionSteps.Header(new ReviewGroup("correctness", ["A"], false, "standard", 1)).ShouldBe("standard tier");
        ReviewSelectionSteps.Header(new ReviewGroup("correctness", ["A"], false, "deep", 1) { Route = ReviewModelRoute.Severity("deep") })
            .ShouldBe("deep tier");
        ReviewSelectionSteps.Header(new ReviewGroup("style@cheap", ["A"], false, "cheap", 1) { Route = new("tier", "cheap", "check") })
            .ShouldBe("cheap tier, from check");
        ReviewSelectionSteps.Header(new ReviewGroup("s@chain-c", ["A"], false, "standard", 1) { Route = new("chain", "completions-cheap", "folder") })
            .ShouldBe("chain completions-cheap, from folder");
        ReviewSelectionSteps.Header(new ReviewGroup("s@profile-codex", ["A"], false, "deep", 1) { Route = new("profile", "codex", "category") })
            .ShouldBe("profile codex, deep tier, from category");
    }

    [Test]
    public void The_fan_out_records_the_model_and_a_tier_fallback_for_each_transport()
    {
        var group = new ReviewGroup("style@cheap", ["S1"], false, "cheap", 1) { Route = new("tier", "cheap", "check") };
        var delegation = new ReviewAgentSettings();
        ReviewerModel.For(group, delegation, null, "acme/w")
            .ShouldBe(new ReviewerModel("tier", "cheap", "check", "cheap", "ClaudeCode Low", null));

        var cli = new ReviewAgentSettings
        {
            Transport = ReviewAgentTransports.Cli,
            Cli = { Profile = "codex", Profiles = { ["codex"] = new() { Models = { ["standard"] = "gpt-5.6" } } } },
        };
        var model = ReviewerModel.For(group, cli, null, "acme/w");
        model.ShouldBe(new ReviewerModel("tier", "cheap", "check", "cheap", "codex gpt-5.6", "cheap -> standard"));
        model.Describe().ShouldBe("tier cheap from check (codex gpt-5.6); tier cheap -> standard");
        model.IsNotable.ShouldBeTrue();

        var severity = ReviewerModel.For(new ReviewGroup("correctness", ["A"], false, "standard", 1), new ReviewAgentSettings(), null, "acme/w");
        severity.ShouldBe(new ReviewerModel("tier", "standard", "severity", "standard", "ClaudeCode Medium", null));
        severity.IsNotable.ShouldBeFalse("a default group's summary is unchanged");

        ReviewerModel.For(new ReviewGroup("n@chain-c", ["A"], false, "standard", 1) { Route = new("chain", "completions-cheap", "folder") },
            delegation, null, "acme/w").Model.ShouldBeNull("a chain records its model with its usage");
    }

    [Test]
    public void The_cost_line_lists_each_groups_model_and_why_once_a_model_was_chosen()
    {
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-30), Subject = new ReviewSubject { Repo = "acme/w" },
            Iterations = [iteration],
            Nodes =
            [
                Reviewer("correctness", 1, "claude-sonnet", new ReviewerModel("tier", "standard", "severity", "standard", "claude-code sonnet", null)),
                Reviewer("style@cheap", 2, "claude-haiku", new ReviewerModel("tier", "cheap", "check", "cheap", "claude-code haiku", null)),
            ],
        };
        var display = new ReviewCostDisplay(ReviewCostDisplay.Footer, "$", ReviewCostDisplay.Compact);

        var footer = ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null);

        footer.ShouldContain(" · reviewer models: correctness claude&#45;sonnet (tier standard from severity), "
            + $"{ReviewSummaryRenderer.Literal("style@cheap")} claude&#45;haiku (tier cheap from check) · work 0s",
            Case.Sensitive, "GitHub #233: under the round bullet of the iteration it ran in");

        run.Nodes.RemoveAt(1);
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldNotContain("reviewer models:",
            Case.Sensitive, "only the severity rule ran: the line is what it was");
    }

    [Test]
    public async Task A_group_on_a_chain_is_answered_by_the_chain_and_any_other_goes_to_the_inner_runner()
    {
        const string answer = "@abf 1 review-findings/1.0\n=== checks\nS1 pass\n=== end\n";
        var inner = new RecordingRunner();
        var completions = Options.Create(new ReviewCompletionSettings
        {
            Providers = { ["cheap-http"] = new ReviewCompletionProvider { Dialect = "scripted", Model = "mini" } },
            Chains = { ["completions-cheap"] = [new ReviewDecisionChainEntry { Provider = "cheap-http" }] },
        });
        var chain = new CompletionChain([new ScriptedModel(answer)], completions, NullLogger<CompletionChain>.Instance);
        var runner = new ChainReviewAgentRunner(inner, chain, new ReviewAgentSettings());
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "style@chain-completions-cheap", "the pack", "hash", ["S1"], "acme/w", 7,
            "abc", 1, Tier: "standard", Chain: "completions-cheap");

        var result = await runner.RunAsync(request, CancellationToken.None);

        result.Status.ShouldBe(ReviewAgentStatus.Completed);
        result.Text.ShouldBe(answer);
        result.Usage.ShouldNotBeNull().ShouldSatisfyAllConditions(
            u => u.Provider.ShouldBe("cheap-http"), u => u.Model.ShouldBe("mini-1"), u => u.Transport.ShouldBe(ReviewTransport.Http),
            u => u.InputTokens.ShouldBe(10), u => u.CostUsd.ShouldBe(0.001m));
        inner.Requests.ShouldBeEmpty();

        await runner.RunAsync(request with { Chain = null }, CancellationToken.None);
        inner.Requests.ShouldHaveSingleItem();

        var missing = await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(request with { Chain = "nope" }, CancellationToken.None));
        missing.Message.ShouldContain("completion chain 'nope', which is not configured (Review:Completions:Chains)");
    }

    private static ReviewNodeExecution Reviewer(string group, int sequence, string model, ReviewerModel resolved) => new()
    {
        Id = Guid.NewGuid(), NodeId = "reviewer", Iteration = 1, Sequence = sequence, Status = ReviewNodeStatus.Succeeded, ItemKey = group,
        Kind = ReviewNodeKind.Agent, Model = model, InputTokens = 100, OutputTokens = 10, CostUsd = 0.01m, CostBasis = "api-equivalent",
        OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { Model = resolved }),
    };

    [Test]
    public void C2338_Check_tiers_and_chain_fallbacks_share_the_canonical_group_choice()
    {
        var bundle = new ReviewBundle(ReviewLayerKinds.Org, "org", ReviewHost.GitHub, "acme/config", "",
            new string('a', 40), true, null, new Dictionary<string, string> { ["models.yaml"] = "tiers: { audit: deep }" }, []);
        var agents = new ReviewAgentSettings();
        var models = ReviewBundleModels.Resolve(null, [bundle], agents);
        var checks = new[]
        {
            Check("A", "style") with { Model = ReviewModelChoice.Tier("audit") },
            Check("B", "style") with { Model = ReviewModelChoice.Tier("deep") },
            Check("C", "style") with { Model = ReviewModelChoice.Chain("quality") with { Fallback = "audit" } },
            Check("D", "style") with { Model = ReviewModelChoice.Chain("quality") with { Fallback = "deep" } },
        };

        var routes = ReviewModelRouting.ResolveAll(checks, models);
        ReviewModelRouting.Problems(routes, checks, agents, chain => chain == "quality").ShouldBeEmpty();
        var groups = ReviewGrouping.Group(checks, [], 10_000, routes: routes);

        var tierGroup = groups.Single(group => group.Chain is null);
        (tierGroup.Tier, tierGroup.Key).ShouldBe(("deep", "style@deep"));
        tierGroup.CheckIds.Order().ShouldBe(["A", "B"]);
        var chainGroup = groups.Single(group => group.Chain == "quality");
        chainGroup.ChainFallback.ShouldBe("deep");
        chainGroup.CheckIds.Order().ShouldBe(["C", "D"]);
    }

    private static ReviewCheck Check(string id, string category, ReviewSeverity severity = ReviewSeverity.Minor, string? flag = null,
        string? source = null) =>
        new(id, $"Check {id}", category, severity, flag is null ? [] : [flag], "active", false, ReviewCheckTriggers.None, [],
            [new ReviewCheckSection("model", "Prompt", new string('x', 40))], "", source ?? id);

    private sealed class RecordingRunner : IReviewAgentRunner
    {
        public List<ReviewAgentRequest> Requests { get; } = [];

        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(ReviewAgentResult.Pending("inner"));
        }
    }

    private sealed class ScriptedModel(string text) : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == "scripted";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            Task.FromResult(new CompletionResult(text, new DecisionUsage(10, 5), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model + "-1")));
    }
}
