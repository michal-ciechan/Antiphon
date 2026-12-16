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
    public async Task Publish_preview_uses_the_summary_renderer_without_recording_an_artifact()
    {
        var walk = Walk(new() { ShowCost = "summary" });
        IReadOnlyDictionary<string, int>? sections = null;
        var rendered = await ReviewSummaryRenderer.PreviewAsync(walk, "Preview {{round}}\n\n{{findings}}\n",
            (sizes, dropped) => { sections = sizes; dropped.ShouldBeEmpty(); }, CancellationToken.None);
        rendered.ShouldStartWith("Preview 2");
        sections!.Keys.ShouldContain("findings");
        walk.TemplateRender.ShouldBeNull();
        await Should.ThrowAsync<FormatException>(() => ReviewSummaryRenderer.PreviewAsync(
            walk, "{{unknown}}", (_, _) => { }, CancellationToken.None));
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
    public void Footer_mode_adds_a_headline_and_a_collapsed_block_to_the_default_summary_and_the_approval_body()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var nl = Environment.NewLine;
        // GitHub #233: iterations 2 and 3 are round 2; the cached reviewer answer is not a call.
        var line = $"""
            Cost up to publish: &#36;0.44 (&#36;0.40 actual, &#36;0.04 estimated) · 2 rounds · 4 model calls · work 0s · [run](<{url}>)

            <details><summary>Cost and cache details</summary>

            - Round 2 · &#36;0.42 · 2 model calls · work 0s
            - Round 1 · &#36;0.02 · 2 model calls · work 0s
            - Run totals · &#36;0.40 actual · &#36;0.04 estimated · 4 model calls · models: {Models} · 3m12s since start

            </details>
            """.ReplaceLineEndings(nl);

        Render(walk, null).ShouldBe($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}{line}{nl}");
        Render(walk, "{{findings}}\n").ShouldBe("Findings:\n- **F1** major · path: kept\n",
            "an authored template places the figures with slots; the footer is for the default summary");

        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();
        footer.ShouldBe(line.Replace("up to publish", "up to approval").ReplaceLineEndings("\n"));
        ReviewDecideSteps.ApprovalBody(2, [], "No person needed.", footer)
            .ShouldBe($"Approved by Antiphon: round 2 is clean and no rule needs a human.\n\nNo person needed.\n\n{footer}");
    }

    /// <summary>
    /// GitHub #201 follow-up: a run whose every model call the model-call cache served (GitHub #118) used to read "0 model calls"; the
    /// footer now says it was served from the model cache, with how many calls were. The rest of the line is unchanged.
    /// </summary>
    [Test]
    public void A_run_served_entirely_from_the_model_cache_says_so_with_the_cached_call_count_instead_of_0_model_calls()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = WithEscalations(Walk(policy));
        foreach (var node in walk.Run.Nodes.Where(n => n.Model is not null))
            (node.CacheStatus, node.CostUsd, node.InputTokens, node.OutputTokens) = ("hit", 0m, 0, 0);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);

        ReviewRunUsage.From(walk).CachedCalls.ShouldBe(5);
        var cached = ReviewRunUsage.FooterFor(walk, policy, "publish").ShouldNotBeNull();
        cached.ShouldStartWith($"Cost up to publish: &#36;0.00 · 2 rounds · served from the model cache (5 calls) · work 0s · [run](<{url}>)\n");
        cached.ShouldContain("\n- Round 2 · &#36;0.00 · served from the model cache (3 calls) · work 0s\n- Round 1 · &#36;0.00 · served from the model cache (2 calls) · work 0s\n");
        cached.ShouldContain($"\n- Run totals · &#36;0.00 actual · &#36;0.00 estimated · served from the model cache (5 calls) · models: {Models}"
            + " · 2 escalated decision answers, answered by claude&#45;sonnet, jev&#45;http · 3m12s since start\n");

        var one = Walk(policy);
        foreach (var node in one.Run.Nodes.Where(n => n.Model is not null && n.NodeId != "verify").ToList())
            one.Run.Nodes.Remove(node);
        one.Run.Nodes.Single(n => n.NodeId == "verify").CacheStatus = "hit";
        ReviewRunUsage.FooterFor(one, policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · &#36;0.00 estimated · served from the model cache (1 call) · models: verify&#45;scripted&#45;1 · ");

        ReviewRunUsage.FooterFor(Walk(policy), policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · 4 model calls · ", Case.Sensitive, "one cached reviewer answer among calls made keeps the count");
        var none = Walk(policy);
        foreach (var node in none.Run.Nodes.Where(n => n.Model is not null).ToList())
            none.Run.Nodes.Remove(node);
        ReviewRunUsage.FooterFor(none, policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · 0 model calls · models: none · ", Case.Sensitive, "no usage at all is not a cache hit");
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

        var line = $"""
            Cost up to publish: &#36;0.44 (&#36;0.40 actual, &#36;0.04 estimated) · 2 rounds · 4 model calls · work 0s · [run](<{url}>)

            <details><summary>Cost and cache details</summary>

            - Round 2 · &#36;0.42 · 2 model calls · work 0s
            - Round 1 · &#36;0.02 · 2 model calls · work 0s
            - Run totals · &#36;0.40 actual · &#36;0.04 estimated · 4 model calls · models: {Models} · 2 escalated decision answers, answered by claude&#45;sonnet, jev&#45;http · 3m12s since start

            </details>
            """.ReplaceLineEndings(nl);
        Render(walk, null).ShouldBe($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}{line}{nl}",
            "the trace-only executions add no cost or calls; a confident answer is not counted");
        ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldBe(line.Replace("up to publish", "up to approval").ReplaceLineEndings("\n"));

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
            .ShouldContain(" · 1 escalated decision answer, answered by claude&#45;sonnet · 3m12s since start");

        var hidden = WithEscalations(Walk(new()));
        Render(hidden, "{{findings}}\n\n{{decisions.escalations}}\n").ShouldBe("Findings:\n- **F1** major · path: kept\n\n\n",
            "the escalations slot is a usage slot: empty while ShowCost is off");
        hidden.Warnings.ShouldBe(["Review:Policy:ShowCost is off, so the summary template's cost and usage slots are empty."]);
    }

    /// <summary>
    /// GitHub #128: with each escalated execution's chain calls stored, the footer adds what the escalated calls cost beyond the
    /// first answer. An execution without stored calls (an older row) or with calls left out at the cap keeps the #132 text.
    /// </summary>
    [Test]
    public void Escalated_decision_answers_show_the_extra_cost_of_the_escalated_calls_when_the_calls_are_stored()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = WithStoredCalls(Walk(policy));

        ReviewRunUsage.FooterFor(walk, policy, "publish").ShouldNotBeNull().ShouldContain(
            " · 2 escalated decision answers (+&#36;0.0042), answered by claude&#45;sonnet, jev&#45;http · 3m12s since start",
            Case.Sensitive, "only the second categorise call re-asked an answered question; a skipped first entry costs nothing extra");
        ReviewRunUsage.From(walk).EscalationCostUsd.ShouldBe(0.0042m);

        var older = WithStoredCalls(Walk(policy));
        older.Run.Nodes.Add(Traces("categorise", 9, Trace("reach", ["jev-http"], "claude-cli", "claude-sonnet")));
        ReviewRunUsage.FooterFor(older, policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · 3 escalated decision answers, answered by claude&#45;sonnet, jev&#45;http · 3m12s since start", Case.Sensitive,
                "one escalated execution without stored calls keeps the line without a partial figure");

        var capped = Walk(policy);
        var many = Enumerable.Range(0, NodeDecisionFields.MaxStoredCalls + 1)
            .Select(i => Call("categorise", i % 2, "jev-http", "ok", 0.001m, "changeKind")).ToArray();
        capped.Run.Nodes.Add(WithCalls("categorise", 7, [Trace("changeKind", ["jev-http"], "claude-cli", "claude-sonnet")], many));
        ReviewRunUsage.From(capped).EscalationCostUsd.ShouldBeNull("calls past the cap are not stored, so the figure would be partial");
        ReviewRunUsage.FooterFor(capped, policy, "publish").ShouldNotBeNull()
            .ShouldContain(" · 1 escalated decision answer, answered by claude&#45;sonnet · model time ", Case.Sensitive,
                "the stored calls' latency is model time in the totals");

        ReviewRunUsage.From(Walk(policy)).EscalationCostUsd.ShouldBeNull("no answer escalated");
    }

    /// <summary>GitHub #128: escalation spend is every call after the first answered call of one chain run, in the order made.</summary>
    [Test]
    public void Escalated_call_cost_counts_the_calls_after_a_chain_run_first_answered()
    {
        decimal Cost(params DecisionCall[] calls) => ReviewRunUsage.EscalatedCallCost(NodeDecisionFields.Bound(calls));

        Cost(Call("c", 0, "a", "ok", 0.01m), Call("c", 1, "b", "ok", 0.02m)).ShouldBe(0.02m);
        Cost(Call("c", 0, "a", "ok", 0.01m), Call("c", 0, "a", "ok", 0.01m)).ShouldBe(0m, "the same entry answering again is a new chain run");
        Cost(Call("c", 0, "a", "rate-limited", 0m), Call("c", 0, "a", "ok", 0.01m), Call("c", 1, "b", "ok", 0.03m))
            .ShouldBe(0.03m, "a retry follows a failure, not an answer");
        Cost(Call("c", 0, "a", "ok", 0.01m), Call("c", 1, "b", "ok", 0.02m), Call("c", 0, "a", "ok", 0.01m), Call("c", 1, "b", "ok", 0.04m))
            .ShouldBe(0.06m, "two chain runs (select batches), each escalating once");
        Cost(Call("c", 0, "a", "SchemaFailure", 0.05m), Call("c", 1, "b", "ok", 0.02m))
            .ShouldBe(0m, "a paid wrong-shaped answer before the first answer is a fallback, not an escalation");
        Cost(Call("units", 0, "a", "ok", 0.01m), Call("verify", 1, "b", "ok", 0.02m)).ShouldBe(0m, "another chain is another run");
    }

    /// <summary>
    /// GitHub #194, the issue's run: round 1 ran 09:51:00 to 09:52:30 (one 51 s reviewer call inside its fan-out, a 3 s decision
    /// call and a 10 s completion call), await-fixes waited for the author's push until 11:17:25 with four record-drift steps of
    /// 0.2 s while the base moved, and round 2 ran 11:17:26 to 11:18:08. The footer used to end with a bare <c>1h27m</c>.
    /// </summary>
    [Test]
    public void The_footer_labels_the_time_work_first_with_models_and_waited_by_party_and_the_slots_give_each_part()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = TimedWalk(policy, At(11, 18, 8));
        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();
        // GitHub #233: work and waited in the headline, each round's in its bullet, the model time and wall clock in the totals.
        footer.ShouldStartWith("Cost up to approval: &#36;0.03 · 2 rounds · 3 model calls · work 2m12s · waited 1h24m on author · [run](<");
        footer.ShouldContain("\n- Round 2 · &#36;0.00 · 0 model calls · work 42s\n- Round 1 · &#36;0.03 · 3 model calls · work 1m30s · waited 1h24m on author\n");
        footer.ShouldContain(" · model time 1m04s · 1h27m since start\n");

        var timing = ReviewRunUsage.From(walk).Timing;
        timing.Work.ShouldBe(TimeSpan.FromMilliseconds(132_800), "the fan-out and its reviewer overlap and count once; the gaps are queued time");
        timing.Models.ShouldBe(TimeSpan.FromSeconds(64));
        timing.WaitedOn(ReviewRunTiming.Author).ShouldBe(TimeSpan.FromMilliseconds(5_094_200), "the wait re-entered after each record-drift");

        const string template = "{{findings}}\n\nwork {{duration.work}} · models {{duration.models}} · waited {{duration.waited}} (author "
            + "{{duration.waited.author}}, human {{duration.waited.human}}, ci {{duration.waited.ci}}, base {{duration.waited.base}}) · "
            + "{{duration.sinceStart}} since start (run {{duration.run}}, iteration {{duration.iteration}})\n";
        ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeTrue("the new slots sit inside a line");
        var hidden = TimedWalk(new(), At(11, 18, 8));
        Render(hidden, template).ShouldEndWith("work 2m12s · models 1m04s · waited 1h24m (author 1h24m, human 0s, ci 0s, base 0s) · "
            + "1h27m since start (run 1h27m, iteration 42s)\n", Case.Sensitive, "duration.run is the alias of duration.sinceStart");
        hidden.Warnings.ShouldBeEmpty("durations are not cost figures, so ShowCost off leaves them in");

        // A person at an open gate: the wait is still counted up to now, and each party's share is named.
        var gated = TimedWalk(policy, At(11, 23, 8), gate: true);
        ReviewRunUsage.FooterFor(gated, policy, "approval").ShouldNotBeNull()
            .ShouldContain(" · work 2m12s · waited 1h29m (author 1h24m, people 5m00s) · [run](<", Case.Sensitive, "each party's share in the headline");
        ReviewRunUsage.FooterFor(gated, policy, "approval").ShouldNotBeNull()
            .ShouldContain("\n- Round 2 · &#36;0.00 · 0 model calls · work 42s · waited 5m00s on a person\n");

        // A wait node names who it waits on with waitsOn; an unknown party is invalid.
        var graph = ReviewWorkflowYaml.LoadDefault();
        WorkflowDefinition WaitsOn(string party) => graph with
        {
            Nodes = graph.Nodes.Select(n => n.Id == "await-fixes"
                ? n with { Params = new Dictionary<string, object?>(n.Params) { [ReviewRunTiming.WaitsOnParam] = party } }
                : n).ToList(),
        };
        ReviewWorkflowValidator.Validate(WaitsOn("ci")).Valid.ShouldBeTrue();
        ReviewWorkflowValidator.Validate(WaitsOn("robot")).Valid.ShouldBeFalse();
        ReviewRunUsage.FooterFor(TimedWalk(policy, At(11, 18, 8), workflow: WaitsOn("ci")), policy, "approval").ShouldNotBeNull()
            .ShouldContain(" · waited 1h24m on CI · ");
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
        Render(Walk(policy, "acme/costs"), null).ShouldContain("Cost up to publish: €0.44 (€0.40 actual, €0.04 estimated)");
        Render(Walk(policy, "acme/widgets"), null).ShouldNotContain("Cost up to");
        policy.ForRepo("acme/costs").Policy.CostLayout.ShouldBe("compact", "an unset display setting keeps the instance value");

        policy.ShowCost = "footer";
        Render(Walk(policy, "acme/quiet"), null).ShouldNotContain("Cost up to", Case.Sensitive, "the repo turns it off");
        Render(Walk(policy, "acme/widgets"), null).ShouldContain("Cost up to publish: &#36;0.44");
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
    /// GitHub #278 point 5: an author's own shape. The verdict, counts, bare run URL, fix check, carried and cost slots render in an
    /// authored Publish summary and an authored approval body; the cost slots need ShowCost.
    /// </summary>
    [Test]
    public void The_verdict_count_run_url_and_cost_slots_render_in_an_authored_summary_and_approval()
    {
        const string template = """
            {{verdict.emoji}} {{verdict.label}} · {{counts.blocker}}/{{counts.major}}/{{counts.minor}}/{{counts.nit}} ({{counts.open}} open) · <a href="{{run.url}}">run</a>

            {{findings}}

            {{fixCheck}}

            {{stillOpen}}

            {{costDetails}}
            """;
        ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeTrue();
        var walk = Walk(new() { ShowCost = "summary" });
        var body = Render(walk, template);
        body.ShouldStartWith($"⚠️ MAJOR · 0/1/0/0 (1 open) · <a href=\"{PublicBaseUrl}/reviews/{walk.Run.Id}\">run</a>\n\nFindings:\n- **F1** major");
        body.ShouldContain("<details><summary>Cost and cache details</summary>");
        body.ShouldNotContain("Cost up to publish", Case.Sensitive, "costDetails is the collapsed block alone");
        walk.Warnings.ShouldBeEmpty();

        var hidden = Walk(new());
        Render(hidden, template).ShouldNotContain("Cost and cache details");
        hidden.Warnings.ShouldContain(w => w.Contains("ShowCost is off"));

        const string approval = "{{verdict.emoji}} <a href=\"{{run.url}}\">Antiphon review</a> · {{verdict.label}} · {{counts.open}} open\n\n{{defaultBody}}\n\n{{costDetails}}\n";
        var warnings = new List<string>();
        ReviewGateSummary.RenderApproval(approval, Facts("https://a.test/reviews/1?x=1&y=2", 1), "Approved by Antiphon.", null,
                warnings, ("Cost: x\n\n<details>d</details>", "<details>d</details>"))
            .ShouldBe("✅ <a href=\"https://a.test/reviews/1?x=1&amp;y=2\">Antiphon review</a> · APPROVED · 1 open\n\nApproved by Antiphon.\n\n<details>d</details>\n");
        warnings.ShouldBeEmpty();
        var off = ReviewGateSummary.RenderApproval("{{defaultBody}}\n\n{{cost.footer}}\n", Facts(null, 0), "Approved.", null, warnings)
            .ShouldNotBeNull();
        off.ShouldStartWith("Approved.");
        off.ShouldNotContain("Cost", Case.Sensitive, "ShowCost off: the cost slots are empty");

        static ApprovalSummaryFacts Facts(string? url, int open) => new(2, 3, "Lease fix", "acme/widgets #7", "acme/widgets", 7, url,
            new ReviewCompactSummary.Counts(0, 0, open, 0), 0, null, null);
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
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }

    private static DateTime At(int hour, int minute, double second) =>
        new DateTime(2026, 12, 3, hour, minute, 0, DateTimeKind.Utc).AddSeconds(second);

    /// <summary>GitHub #194: the issue's run (see the test), at <paramref name="now"/>; with a human-approve gate open since 11:18:08.</summary>
    private static ReviewWalk TimedWalk(ReviewPolicySettings policy, DateTime now, bool gate = false, WorkflowDefinition? workflow = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = PublicBaseUrl }))
            .BuildServiceProvider();
        var sequence = 0;
        var nodes = new List<ReviewNodeExecution>();
        ReviewNodeExecution Step(string nodeId, ReviewNodeKind kind, int iteration, DateTime start, DateTime? end, string? outcome = null)
        {
            var execution = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), NodeId = nodeId, Kind = kind, Iteration = iteration, Sequence = ++sequence,
                Status = end is null ? ReviewNodeStatus.Waiting : ReviewNodeStatus.Succeeded, StartedAt = start, CompletedAt = end, Outcome = outcome,
            };
            nodes.Add(execution);
            return execution;
        }
        DecisionCall CallAt(DateTime start, double seconds) =>
            new DecisionCall("c", 0, "jev-http", "Http", "jev-1", "ok", ["q"], 100, 10, 0.001m, "actual", TimeSpan.FromSeconds(seconds)) { StartedAt = start };

        Step("intake", ReviewNodeKind.Code, 1, At(9, 51, 0), At(9, 51, 2));
        var categorise = Step("categorise", ReviewNodeKind.Decision, 1, At(9, 51, 2), At(9, 51, 6));
        categorise.Model = "jev-1";
        categorise.CostUsd = 0.001m;
        categorise.OutputJson = NodeDecisionFields.Write(null, [], [CallAt(At(9, 51, 2.5), 3)]);
        Step("review", ReviewNodeKind.FanOut, 1, At(9, 51, 6), At(9, 52, 0));
        var reviewer = Step("reviewer", ReviewNodeKind.Agent, 1, At(9, 51, 8), At(9, 51, 59));
        reviewer.ItemKey = "correctness";
        reviewer.Model = "claude-scripted";
        reviewer.CostUsd = 0.02m;
        var verify = Step("verify", ReviewNodeKind.Completion, 1, At(9, 52, 0), At(9, 52, 12));
        verify.Model = "verify-1";
        verify.CostUsd = 0.01m;
        verify.OutputJson = NodeDecisionFields.Write(null, [], [CallAt(At(9, 52, 1), 10)]);
        Step("publish", ReviewNodeKind.Code, 1, At(9, 52, 12), At(9, 52, 20));
        Step("route", ReviewNodeKind.Code, 1, At(9, 52, 20), At(9, 52, 30), "findings");
        var waitFrom = At(9, 52, 30);
        foreach (var moved in new[] { At(10, 10, 0), At(10, 30, 0), At(10, 50, 0), At(11, 5, 0) })
        {
            Step("await-fixes", ReviewNodeKind.Wait, 1, waitFrom, moved, "base-moved");
            Step("record-drift", ReviewNodeKind.Code, 1, moved, moved.AddMilliseconds(200));
            waitFrom = moved.AddMilliseconds(200);
        }
        Step("await-fixes", ReviewNodeKind.Wait, 1, waitFrom, At(11, 17, 25), "push");
        Step("intake", ReviewNodeKind.Code, 2, At(11, 17, 26), At(11, 17, 30));
        Step("simple-change", ReviewNodeKind.Code, 2, At(11, 17, 30), At(11, 17, 50));
        Step("needs-human-approval", ReviewNodeKind.Code, 2, At(11, 17, 50), At(11, 18, 0));
        Step("bot-approve", ReviewNodeKind.Code, 2, At(11, 18, 0), At(11, 18, 8));
        if (gate)
            Step("human-approve", ReviewNodeKind.Gate, 2, At(11, 18, 8), null);

        var current = new ReviewIteration { Iteration = 2, Round = 2, StartedAt = At(11, 17, 26) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 2, StartedAt = At(9, 51, 0),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix" },
            Iterations = [new() { Iteration = 1, Round = 1, StartedAt = At(9, 51, 0) }, current],
            Nodes = nodes,
        };
        return new ReviewWalk(services, null!, null!, run, current, workflow ?? ReviewWorkflowYaml.LoadDefault(),
            new FakeTimeProvider(new DateTimeOffset(now)));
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

    /// <summary>
    /// GitHub #128: categorise escalated changeKind from jev-http to openai-http (the second call re-asked it at $0.0042), and
    /// needs-human-approval took humanApproval from its second entry after the first was not configured (no extra spend).
    /// </summary>
    private static ReviewWalk WithStoredCalls(ReviewWalk walk)
    {
        walk.Run.Nodes.Add(WithCalls("categorise", 7, [Trace("changeKind", ["jev-http"], "claude-cli", "claude-sonnet")],
            Call("categorise", 0, "jev-http", "ok", 0.0001m, "changeKind", "reach"),
            Call("categorise", 1, "openai-http", "ok", 0.0042m, "changeKind")));
        walk.Run.Nodes.Add(WithCalls("needs-human-approval", 8,
            [new DecisionAnswerTrace("humanApproval", "no", 0.8, null, false, "jev-http", null, 0.7, true, [])],
            Call("approval", 0, "seat", "not-configured", 0m, "humanApproval"),
            Call("approval", 1, "jev-http", "ok", 0.0003m, "humanApproval")));
        return walk;
    }

    private static DecisionCall Call(string chain, int entry, string provider, string outcome, decimal cost, params string[] questions) =>
        new(chain, entry, provider, "Http", outcome == "ok" ? $"{provider}-1" : null, outcome, questions, 100, 10, cost, "actual",
            TimeSpan.FromMilliseconds(50));

    private static ReviewNodeExecution WithCalls(string nodeId, int sequence, DecisionAnswerTrace[] answers, params DecisionCall[] calls) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = 3, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Kind = ReviewNodeKind.Decision, OutputJson = NodeDecisionFields.Write(null, answers, calls),
    };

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
