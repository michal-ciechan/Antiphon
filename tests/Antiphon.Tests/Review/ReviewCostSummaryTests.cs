using System.Text;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Markdig;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #114: run cost, tokens, models and duration in the published summary and the bot approval, from the usage stored
/// on the node executions. The walk's services hold only settings, so a model call would throw: every figure comes from rows.
/// </summary>
[Category("Unit")]
public class ReviewCostSummaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const string PublicBaseUrl = "https://antiphon.test";
    private const string Models = "claude&#45;scripted, jev&#45;scripted&#45;1, verify&#45;scripted&#45;1";

    private const string AllSlots = """
        ## {{run.title}}: {{cost.total}} ({{cost.actual}} actual, {{cost.estimated}} estimated)

        {{findings}}

        Round {{cost.round}} · iteration {{cost.iteration}} · {{tokens.input}} in, {{tokens.output}} out · {{calls}} calls · {{models}} · {{duration.run}} / {{duration.iteration}} · {{runLink}}

        {{cost.byStage}}

        {{cost.byModel}}

        {{decisions.escalations}}
        """;

    [Test]
    public void The_usage_slots_pass_validation_and_render_from_stored_rows_with_actual_and_estimated_apart()
    {
        ReviewSummaryTemplate.TryParse(AllSlots, null, out _).ShouldBeTrue();
        var graph = ReviewWorkflowYaml.LoadDefault();
        var publish = graph.Node("publish")! with
        {
            Params = new Dictionary<string, object?>(graph.Node("publish")!.Params) { ["summaryTemplate"] = AllSlots },
        };
        ReviewWorkflowValidator.Validate(graph with { Nodes = graph.Nodes.Select(n => n.Id == "publish" ? publish : n).ToList() })
            .Valid.ShouldBeTrue("the new slots are in the closed list");
        ReviewSummaryTemplate.TryParse("{{findings}}\nCost: {{cost.byStage}}", null, out _).ShouldBeFalse("a breakdown is a section slot");
        ReviewSummaryTemplate.TryParse("{{findings}}\n{{cost.unknown}}", null, out _).ShouldBeFalse("still a closed list");

        var walk = Walk(new() { ShowCost = "summary" });
        var link = ReviewRunUrl.Link(PublicBaseUrl, walk.Run.Id)!;
        var body = Render(walk, AllSlots, runLink: link);

        body.ShouldStartWith("## Lease fix: &#36;0.44 (&#36;0.40 actual, &#36;0.04 estimated)\n\nFindings:\n- **F1** major · path: kept\n\n");
        body.ShouldContain($"Round &#36;0.42 · iteration &#36;0.40 · 4,800 in, 650 out · 4 calls · {Models} · 3m12s / 45s · {link}\n");
        body.Split(link).Length.ShouldBe(2, "a template that places the run link gets no second one");
        body.ShouldContain("""
            **Cost by stage, up to publish**
            - categorise: &#36;0.0003 actual, &#36;0.00 estimated · 1 model call · jev&#45;scripted&#45;1
            - reviewer: &#36;0.00 actual, &#36;0.04 estimated · 2 model calls · claude&#45;scripted
            - verify: &#36;0.40 actual, &#36;0.00 estimated · 1 model call · verify&#45;scripted&#45;1
            """.ReplaceLineEndings("\n"));
        body.ShouldContain("""
            **Cost by model, up to publish**
            - verify&#45;scripted&#45;1: &#36;0.40 actual, &#36;0.00 estimated · 1 model call · 500 input and 50 output tokens
            - claude&#45;scripted: &#36;0.00 actual, &#36;0.04 estimated · 2 model calls · 4,000 input and 600 output tokens
            - jev&#45;scripted&#45;1: &#36;0.0003 actual, &#36;0.00 estimated · 1 model call · 300 input and 0 output tokens
            """.ReplaceLineEndings("\n"));
        body.ShouldEndWith("**Escalated decision answers, up to publish** · None", Case.Sensitive, "no answer escalated (GitHub #132)");
        walk.Warnings.ShouldBeEmpty();
    }

    [Test]
    public void Amounts_use_two_places_or_four_under_a_cent_with_the_configured_symbol_and_durations_are_short()
    {
        var dollars = ReviewCostDisplay.Hidden;
        ReviewRunUsage.Money(0m, dollars).ShouldBe("&#36;0.00");
        ReviewRunUsage.Money(0.0042m, dollars).ShouldBe("&#36;0.0042");
        ReviewRunUsage.Money(0.00004m, dollars).ShouldBe("&#36;0.0000");
        ReviewRunUsage.Money(0.01m, dollars).ShouldBe("&#36;0.01");
        ReviewRunUsage.Money(1.239m, dollars).ShouldBe("&#36;1.24");
        ReviewRunUsage.Money(0.42m, dollars with { CurrencySymbol = "€" }).ShouldBe("€0.42");
        ReviewRunUsage.Money(0.42m, dollars with { CurrencySymbol = "US$" }).ShouldBe("US&#36;0.42");

        ReviewRunUsage.Duration(TimeSpan.FromSeconds(45.9)).ShouldBe("45s");
        ReviewRunUsage.Duration(TimeSpan.FromSeconds(192)).ShouldBe("3m12s");
        ReviewRunUsage.Duration(TimeSpan.FromMinutes(62)).ShouldBe("1h02m");
        ReviewRunUsage.Duration(TimeSpan.FromSeconds(-5)).ShouldBe("0s");
    }

    [Test]
    public void The_table_layout_renders_the_breakdowns_as_pipe_tables()
    {
        var walk = Walk(new() { ShowCost = "summary", CostLayout = "table", CostCurrencySymbol = "€" });
        var body = Render(walk, "{{findings}}\n\n{{cost.byStage}}\n\n{{cost.byModel}}\n");

        body.ShouldContain("""
            **Cost by stage, up to publish**

            | Stage | Actual | Estimated | Calls | Models |
            |---|---:|---:|---:|---|
            | categorise | €0.0003 | €0.00 | 1 | jev&#45;scripted&#45;1 |
            | reviewer | €0.00 | €0.04 | 2 | claude&#45;scripted |
            | verify | €0.40 | €0.00 | 1 | verify&#45;scripted&#45;1 |
            """.ReplaceLineEndings("\n"));
        body.ShouldContain("| claude&#45;scripted | €0.00 | €0.04 | 4,000 | 600 | 2 |");
        var html = Markdown.ToHtml(body, new MarkdownPipelineBuilder().UsePipeTables().Build());
        html.Split("<table>").Length.ShouldBe(3, "both breakdowns are tables");
    }

    /// <summary>The acceptance check: with ShowCost off the posted bodies are the bytes they were before GitHub #114.</summary>
    [Test]
    public void ShowCost_off_leaves_the_default_summary_and_the_approval_body_byte_for_byte()
    {
        var nl = Environment.NewLine;
        var legacy = $"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}";
        foreach (var policy in new ReviewPolicySettings[] { new(), new() { ShowCost = "off" }, new() { ShowCost = "summary" } })
        {
            var walk = Walk(policy);
            Encoding.UTF8.GetBytes(Render(walk, null)).ShouldBe(Encoding.UTF8.GetBytes(legacy), $"ShowCost {policy.ShowCost}");
            ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldBeNull();
            Encoding.UTF8.GetBytes(ReviewDecideSteps.ApprovalBody(2, [], null, ReviewRunUsage.FooterFor(walk, policy, "approval")))
                .ShouldBe(Encoding.UTF8.GetBytes("Approved by Antiphon: round 2 is clean and no rule needs a human."));
            walk.Warnings.ShouldBeEmpty();
        }

        var template = "Custom {{round}}\n\n{{findings}}\n";
        Render(Walk(new()), template).ShouldBe("Custom 2\n\nFindings:\n- **F1** major · path: kept\n");

        var hidden = Walk(new());
        var withSlots = Render(hidden, "Spent {{cost.total}} on {{calls}} calls in {{duration.run}}\n\n{{findings}}\n\n{{cost.byModel}}\n");
        withSlots.ShouldBe("Spent  on  calls in 3m12s\n\nFindings:\n- **F1** major · path: kept\n\n\n",
            "usage slots render empty while ShowCost is off; duration is not a cost figure");
        hidden.Warnings.ShouldBe(["Review:Policy:ShowCost is off, so the summary template's cost and usage slots are empty."]);
    }

    [Test]
    public void Footer_mode_adds_one_labelled_line_to_the_default_summary_and_the_approval_body()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var line = $"Cost up to publish: &#36;0.40 actual · &#36;0.04 estimated · 4 model calls · models: {Models} · round 2 · 3m12s · [run](<{url}>)";
        var nl = Environment.NewLine;

        Render(walk, null).ShouldBe($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}{line}{nl}");
        Render(walk, "{{findings}}\n").ShouldBe("Findings:\n- **F1** major · path: kept\n",
            "an authored template places the figures with slots; the footer is for the default summary");

        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();
        footer.ShouldBe(line.Replace("up to publish", "up to approval"));
        ReviewDecideSteps.ApprovalBody(2, [], "No person needed.", footer)
            .ShouldBe($"Approved by Antiphon: round 2 is clean and no rule needs a human.\n\nNo person needed.\n\n{footer}");
    }

    /// <summary>
    /// GitHub #132: escalated decision answers come from the GitHub #104 traces stored in the executions' output. Per-escalation
    /// cost is not stored, so the line gives the count and the models that answered; the cost stays inside the run totals.
    /// </summary>
    [Test]
    public void Escalated_decision_answers_show_in_the_footer_and_the_escalations_slot_from_the_stored_traces()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = WithEscalations(Walk(policy));
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var nl = Environment.NewLine;

        var line = $"Cost up to publish: &#36;0.40 actual · &#36;0.04 estimated · 4 model calls · models: {Models}"
            + $" · 2 escalated decision answers, answered by claude&#45;sonnet, jev&#45;http · round 2 · 3m12s · [run](<{url}>)";
        Render(walk, null).ShouldBe($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}{line}{nl}",
            "the trace-only executions add no cost or calls; a confident answer is not counted");
        ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldBe(line.Replace("up to publish", "up to approval"));

        Render(walk, "{{findings}}\n\n{{decisions.escalations}}\n").ShouldEndWith("""
            **Escalated decision answers, up to publish**
            - categorise · changeKind: from jev&#45;http → openai&#45;http, answered by claude&#45;sonnet
            - needs&#45;human&#45;approval · humanApproval: from an earlier entry, answered by jev&#45;http

            """.ReplaceLineEndings("\n"));
        walk.Warnings.ShouldBeEmpty();

        var table = WithEscalations(Walk(new() { ShowCost = "summary", CostLayout = "table" }));
        var body = Render(table, "{{findings}}\n\n{{decisions.escalations}}\n");
        body.ShouldContain("""
            | Stage | Question | Escalated from | Answered by |
            |---|---|---|---|
            | categorise | changeKind | jev&#45;http → openai&#45;http | claude&#45;sonnet |
            | needs&#45;human&#45;approval | humanApproval | an earlier entry | jev&#45;http |
            """.ReplaceLineEndings("\n"));
        Markdown.ToHtml(body, new MarkdownPipelineBuilder().UsePipeTables().Build()).ShouldContain("<table>");

        var one = Walk(policy);
        one.Run.Nodes.Add(Traces("categorise", 7, Trace("changeKind", ["jev-http"], "claude-cli", "claude-sonnet")));
        ReviewRunUsage.FooterFor(one, policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · 1 escalated decision answer, answered by claude&#45;sonnet · round 2");

        var hidden = WithEscalations(Walk(new()));
        Render(hidden, "{{findings}}\n\n{{decisions.escalations}}\n").ShouldBe("Findings:\n- **F1** major · path: kept\n\n\n",
            "the escalations slot is a usage slot: empty while ShowCost is off");
        hidden.Warnings.ShouldBe(["Review:Policy:ShowCost is off, so the summary template's cost and usage slots are empty."]);
    }

    [Test]
    public void A_repo_entry_overrides_ShowCost_and_its_display_settings()
    {
        var policy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Policy:Repos:acme/costs:ShowCost"] = "footer",
            ["Review:Policy:Repos:acme/costs:CostCurrencySymbol"] = "€",
            ["Review:Policy:Repos:acme/quiet:ShowCost"] = "off",
        }).Build().GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>()!;

        policy.ShowCost.ShouldBe("off", "the instance default");
        Render(Walk(policy, "acme/costs"), null).ShouldContain("Cost up to publish: €0.40 actual · €0.04 estimated");
        Render(Walk(policy, "acme/widgets"), null).ShouldNotContain("Cost up to");
        policy.ForRepo("acme/costs").Policy.CostLayout.ShouldBe("compact", "an unset display setting keeps the instance value");

        policy.ShowCost = "footer";
        Render(Walk(policy, "acme/quiet"), null).ShouldNotContain("Cost up to", Case.Sensitive, "the repo turns it off");
        Render(Walk(policy, "acme/widgets"), null).ShouldContain("Cost up to publish: &#36;0.40");
    }

    [Test]
    public void An_unknown_ShowCost_or_layout_or_an_unusable_symbol_stops_startup()
    {
        var options = new ReviewPolicySettings
        {
            ShowCost = "sometimes",
            CostLayout = "grid",
            Repos = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/costs"] = new() { ShowCost = "Footer", CostCurrencySymbol = "dollars!!!" },
                ["acme/fine"] = new() { ShowCost = " summary ", CostLayout = "TABLE", CostCurrencySymbol = "€" },
            },
        };

        ReviewPolicySettingsValidator.Problems(options).ShouldBe([
            "Review:Policy:ShowCost 'sometimes' is not off, summary or footer.",
            "Review:Policy:CostLayout 'grid' is not compact or table.",
            "Review:Policy:Repos:acme/costs:CostCurrencySymbol is longer than 8 characters.",
        ]);

        var services = new ServiceCollection();
        services.AddOptions<ReviewPolicySettings>()
            .Bind(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Review:Policy:ShowCost"] = "always" })
                .Build().GetSection(ReviewPolicySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ReviewPolicySettings>, ReviewPolicySettingsValidator>();
        using var provider = services.BuildServiceProvider();
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ReviewPolicySettings>>().Value)
            .Message.ShouldContain("Review:Policy:ShowCost 'always' is not off, summary or footer.");
        new ReviewPolicySettingsValidator().Validate(null, new ReviewPolicySettings()).Succeeded.ShouldBeTrue("the defaults pass");
    }

    /// <summary>
    /// A round-2 run in its third iteration: iteration 1 (round 1) categorised and reviewed, iteration 2 reviewed again,
    /// iteration 3 verified and took one reviewer answer from the model-call cache (not a call). Started 3m12s ago; the
    /// current iteration 45s ago.
    /// </summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy, string repo = "acme/widgets")
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = PublicBaseUrl }))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = now.AddSeconds(-45) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 2, StartedAt = now.AddSeconds(-192),
            Subject = new ReviewSubject { Repo = repo, Title = "Lease fix" },
            Iterations = [new() { Iteration = 1, Round = 1 }, new() { Iteration = 2, Round = 2 }, current],
            Nodes =
            [
                Usage("categorise", 1, 1, "jev-scripted-1", 300, 0, 0.0003m, "actual"),
                Usage("reviewer", 1, 2, "claude-scripted", 2000, 300, 0.02m, "api-equivalent"),
                Usage("reviewer", 2, 3, "claude-scripted", 2000, 300, 0.02m, "api-equivalent"),
                Usage("reviewer", 3, 4, "claude-scripted", 0, 0, 0m, "api-equivalent", cache: "hit"),
                Usage("verify", 3, 5, "verify-scripted-1", 500, 50, 0.40m, "actual"),
                new() { Id = Guid.NewGuid(), NodeId = "publish", Iteration = 3, Sequence = 6, Status = ReviewNodeStatus.Running },
            ],
        };
        return new ReviewWalk(services, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }

    private static ReviewNodeExecution Usage(string nodeId, int iteration, int sequence, string model, long input, long output, decimal cost,
        string basis, string? cache = null) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Model = model, InputTokens = input, OutputTokens = output, CostUsd = cost, CostBasis = basis, CacheStatus = cache,
        ItemKey = nodeId == "reviewer" ? "correctness" : null,
    };

    /// <summary>
    /// Adds two trace-only decision executions (no usage, so the figures are unchanged): categorise escalated changeKind twice
    /// and kept reach from its first entry; needs-human-approval took humanApproval from a later entry after the first was skipped.
    /// </summary>
    private static ReviewWalk WithEscalations(ReviewWalk walk)
    {
        walk.Run.Nodes.Add(Traces("categorise", 7,
            Trace("changeKind", ["jev-http", "openai-http"], "claude-cli", "claude-sonnet"),
            new DecisionAnswerTrace("reach", "2", 0.9, null, false, "jev-http", "jev-1", 0.7, false, [])));
        walk.Run.Nodes.Add(Traces("needs-human-approval", 8,
            new DecisionAnswerTrace("humanApproval", "no", 0.8, null, false, "jev-http", null, 0.7, true, [])));
        return walk;
    }

    private static DecisionAnswerTrace Trace(string question, string[] from, string provider, string model) =>
        new(question, "feature", 0.95, null, false, provider, model, 0.7, true,
            from.Select((p, i) => new DecisionEscalation(p, i + 1 < from.Length ? from[i + 1] : provider, 0.4, 0.7)).ToList());

    private static ReviewNodeExecution Traces(string nodeId, int sequence, params DecisionAnswerTrace[] answers) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = 3, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Kind = ReviewNodeKind.Decision, OutputJson = NodeDecisionFields.Write(null, answers),
    };

    private static string Render(ReviewWalk walk, string? template, string? runLink = null)
    {
        var node = walk.Workflow.Node("publish")!;
        if (template is not null)
            node = node with { Params = new Dictionary<string, object?> { ["summaryTemplate"] = template.ReplaceLineEndings("\n") } };
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, FilePath = "path", Title = "kept" };
        return ReviewSummaryRenderer.Render(walk, node, null, null, [finding], [], 0, null, false, runLink).Body;
    }
}
