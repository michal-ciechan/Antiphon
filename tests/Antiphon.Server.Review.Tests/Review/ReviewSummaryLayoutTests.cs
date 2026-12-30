using System.Text.RegularExpressions;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #278 (operator follow-up): <c>Review:Policy:SummaryShape</c> <c>layout</c> posts the review summary, the bot approval and the gate
/// round summary in <c>Review:Policy:SummaryLayout</c>: a one-line title from placeholders and <c>{{#if}}</c>, the sections in order, folded
/// or open, nested cost and below-bar blocks and the verdict emoji. The policy reader refuses a layout that cannot render or drops the
/// comment's required block; the findings slot of an authored template may now sit inside a plain <c>&lt;details&gt;</c> block. The walk's
/// services hold only settings: no model call, no store.
/// </summary>
[Category("Unit")]
public class ReviewSummaryLayoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string PublicBaseUrl = "https://antiphon.test";
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000000278");
    private static readonly string RunUrl = $"{PublicBaseUrl}/reviews/{RunId}";

    /// <summary>CARD-2508: an inert details tag is the <c>&lt;</c> followed by a zero-width space.</summary>
    private const string Zw = "\u200B";

    [Test]
    public void C2860_Layout_observes_the_yaml_budget_across_documents()
    {
        static string Layout(int depth) => $"title: Deep\n---\n{new string('[', depth)}{new string(']', depth)}";
        ReviewSummaryLayout.Parse(Layout(128)).Title.ShouldBe("Deep");
        Should.Throw<FormatException>(() => ReviewSummaryLayout.Parse(Layout(129)))
            .Message.ShouldContain("nests deeper than 128");
    }

    [Test]
    public void A_title_takes_inline_placeholders_conditions_and_balanced_inline_html_only()
    {
        foreach (var kind in Enum.GetValues<ReviewSummaryTemplateKind>())
            ReviewSummaryLayout.TitleProblem(ReviewSummaryLayout.DefaultTitle, kind).ShouldBeNull($"the default title suits the {kind} comment");
        ReviewSummaryLayout.TitleProblem("<a href=\"{{run.url}}\">run</a> · <b>{{verdict.label}}</b>{{#if counts.open}} · {{counts.open}}{{#if counts.blocker}} ❌{{/if}}{{/if}}",
            ReviewSummaryTemplateKind.Publish).ShouldBeNull();

        foreach (var (title, why) in new[]
        {
            ("", "empty"),
            ("{{nope}}", "an unknown placeholder"),
            ("{{findings}}", "a section is not inline"),
            ("{{#if counts.open}} open", "an unclosed condition"),
            ("open{{/if}}", "a close without an open"),
            ("{{ round }}", "a stray brace"),
            ("line one\nline two", "two lines"),
            ("``` {{round}}", "a code fence"),
            ("<details>{{round}}</details>", "a block tag"),
            ("<!-- {{round}} -->", "a comment that could hide the body"),
            ("<b>{{round}}", "an unclosed tag"),
            ("a < b {{round}}", "a bare <"),
            (new string('x', ReviewSummaryLayout.MaxTitleCharacters + 1), "too long"),
        })
            ReviewSummaryLayout.TitleProblem(title, ReviewSummaryTemplateKind.Publish).ShouldNotBeNull(why);

        // Each comment has its own inline placeholders: the gate's outcome is not the summary's, the summary's round cost not the gate's.
        ReviewSummaryLayout.TitleProblem("{{round.outcome}}", ReviewSummaryTemplateKind.Publish).ShouldNotBeNull();
        ReviewSummaryLayout.TitleProblem("{{round.outcome}} · {{human.reasons}}", ReviewSummaryTemplateKind.Gate).ShouldBeNull();
        ReviewSummaryLayout.TitleProblem("{{cost.round}}", ReviewSummaryTemplateKind.Gate).ShouldNotBeNull();
    }

    [Test]
    public void A_condition_keeps_its_text_only_when_the_value_is_non_empty_and_not_zero()
    {
        var values = new Dictionary<string, string> { ["counts.open"] = "3", ["counts.blocker"] = "0", ["cost.total"] = "", ["round"] = "2" };
        ReviewSummaryLayout.RenderTitle(
                "round {{round}}{{#if counts.open}} · {{counts.open}} open{{#if counts.blocker}} · {{counts.blocker}} blocker{{/if}}{{/if}}{{#if cost.total}} · {{cost.total}}{{/if}}",
                name => values[name])
            .ShouldBe("round 2 · 3 open");
        values["counts.blocker"] = "1";
        values["cost.total"] = "$6.89";
        ReviewSummaryLayout.RenderTitle("{{#if counts.blocker}}{{counts.blocker}} blocker{{/if}}{{#if cost.total}} · {{cost.total}}{{/if}}", name => values[name])
            .ShouldBe("1 blocker · $6.89");
        values["counts.open"] = "0";
        ReviewSummaryLayout.RenderTitle("x{{#if counts.open}} {{#if counts.blocker}}hidden{{/if}}{{/if}}", name => values[name])
            .ShouldBe("x", "an outer false hides the inner block");
    }

    [Test]
    public void The_policy_reader_refuses_unknown_or_repeated_sections_a_dropped_required_block_and_markup_in_an_emoji()
    {
        var policy = new ReviewPolicySettings
        {
            SummaryShape = "layout",
            SummaryLayout = new()
            {
                Title = "{{nope}}",
                Sections = ["stillOpen", "cost", "cost", "extra"],
                Emoji = new() { Major = "<b>!</b>", Approved = ":tada:" },
                Approval = new() { Sections = ["approval"] },
                Gate = new() { Sections = ["outcome", "humanReasons"], Title = "{{gate.kind}}" },
            },
            Repos = { ["acme/widgets"] = new() { SummaryShape = "layouts" } },
        };
        var problems = ReviewPolicySettingsValidator.Problems(policy);
        problems.ShouldContain(p => p.StartsWith("Review:Policy:SummaryLayout:Title names 'nope'", StringComparison.Ordinal));
        problems.ShouldContain("Review:Policy:SummaryLayout:Sections 'extra' is not one of " + string.Join(", ", ReviewSummaryLayout.PublishSections) + ".");
        problems.ShouldContain("Review:Policy:SummaryLayout:Sections names 'cost' twice.");
        problems.ShouldContain("Review:Policy:SummaryLayout:Sections must name findings: a layout cannot drop it.");
        problems.ShouldContain("Review:Policy:SummaryLayout:Approval:Sections must name advice: a layout cannot drop it.");
        problems.ShouldContain(p => p.StartsWith("Review:Policy:SummaryLayout:Emoji:Major '<b>!</b>'", StringComparison.Ordinal));
        problems.ShouldNotContain(p => p.Contains("Emoji:Approved", StringComparison.Ordinal), "a :shortcode: is an emoji");
        problems.ShouldNotContain(p => p.Contains(":Gate:", StringComparison.Ordinal), "the gate layout is usable");
        problems.ShouldContain("Review:Policy:Repos:acme/widgets:SummaryShape 'layouts' is not default, compact or layout.");

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { SummaryShape = "layout" }).ShouldBeEmpty("layout with every default");
    }

    [Test]
    public void A_layout_reads_from_yaml_or_json_bare_or_under_summaryLayout_and_an_unknown_key_or_problem_is_a_format_error()
    {
        var yaml = ReviewSummaryLayout.Parse("""
            summaryLayout:
              collapsed: false
              sections: [findings, cost]
              nested: { cost: false, belowBar: true }
              emoji: { major: ":warning:" }
              gate: { title: "{{human.reasons}}" }
            """);
        yaml.Collapsed.ShouldBe(false);
        yaml.Sections.ShouldBe(["findings", "cost"]);
        yaml.Nested!.BelowBar.ShouldBe(true);
        yaml.Emoji!.Major.ShouldBe(":warning:");
        yaml.Gate!.Title.ShouldBe("{{human.reasons}}");
        ReviewSummaryLayout.Parse("""{ "title": "{{round}}" }""").Title.ShouldBe("{{round}}");

        Should.Throw<FormatException>(() => ReviewSummaryLayout.Parse("titel: x")).Message.ShouldContain("unknown key");
        Should.Throw<FormatException>(() => ReviewSummaryLayout.Parse("sections: [overview]")).Message
            .ShouldContain("Review:Policy:SummaryLayout:Sections must name findings");
        Should.Throw<FormatException>(() => ReviewSummaryLayout.Parse("- just a list")).Message.ShouldContain("must be a mapping");
        Should.Throw<FormatException>(() => ReviewSummaryLayout.Parse("title: [unclosed")).Message.ShouldContain("not valid YAML");
    }

    [Test]
    public void The_summary_layout_folds_the_named_sections_in_order_under_the_rendered_title()
    {
        var policy = new ReviewPolicySettings
        {
            ShowCost = "footer",
            SummaryShape = "layout",
            SummaryLayout = new()
            {
                Title = "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if counts.blocker}} · blockers{{/if}}{{#if cost.total}} · {{cost.total}}{{/if}}",
                Sections = ["stillOpen", "findings", "cost"],
                Emoji = new() { Major = ":warning:" },
            },
        };
        var walk = Walk(policy);
        var nl = Environment.NewLine;
        var body = Render(walk, [Finding("F1", ReviewSeverity.Major, title: "closes early </details> here")], fixCheck: "Fix check: F0 fixed",
            carried: "Still open from earlier rounds: F0");

        body.ShouldStartWith($"<details><summary>:warning: <a href=\"{RunUrl}\">Antiphon review</a> · round 2 · MAJOR · 1 open · &#36;0.44</summary>{nl}{nl}"
            + $"Still open from earlier rounds: F0{nl}{nl}Findings:{nl}- **F1** major");
        body.ShouldContain($"closes early <{Zw}/details> here", Case.Sensitive, "folded, a model-written details tag is inert");
        body.ShouldNotContain("Fix check", Case.Sensitive, "fixCheck is not named");
        body.ShouldNotContain("**Antiphon review**, round", Case.Sensitive, "the title replaces the heading");
        body.IndexOf("Cost and cache details", StringComparison.Ordinal).ShouldBeGreaterThan(body.IndexOf("Findings:", StringComparison.Ordinal));
        body.ShouldEndWith($"</details>{nl}{nl}</details>{nl}", Case.Sensitive, "the cost details nest as their own block, last");
        walk.Warnings.ShouldBeEmpty();

        // Open: the title is the first line; ShowCost off empties the cost without the template warning.
        var open = new ReviewPolicySettings { SummaryShape = "layout", SummaryLayout = new() { Collapsed = false } };
        var plain = Walk(open);
        var opened = Render(plain, [Finding("F1", ReviewSeverity.Minor)]);
        opened.ShouldStartWith($"💬 <a href=\"{RunUrl}\">Antiphon review</a> · round 2 · MINOR · 1 open{nl}{nl}Findings:");
        opened.ShouldNotContain("<details><summary>💬");
        plain.Warnings.ShouldBeEmpty();
    }

    [Test]
    public void Nested_below_bar_lists_those_findings_in_their_own_folded_block()
    {
        var policy = new ReviewPolicySettings
        {
            SummaryShape = "layout",
            SummaryLayout = new() { Sections = ["findings", "belowBar"], Nested = new() { BelowBar = true } },
        };
        var walk = Walk(policy);
        var node = walk.Workflow.Node("publish")!;
        var below = new[] { Finding("F7", ReviewSeverity.Nit, title: "tidy <this>") };
        var body = ReviewSummaryRenderer.Render(walk, node, null, null, [Finding("F1", ReviewSeverity.Major)], [], 1, null, false,
            belowBarFindings: below).Body;
        body.ShouldContain("<details><summary>1 more below this round's bar</summary>");
        body.ShouldContain("- F7 nit · path&#58;&#8203;3: tidy &#60;this&#62;");

        policy.SummaryLayout!.Nested!.BelowBar = false;
        ReviewSummaryRenderer.Render(Walk(policy), node, null, null, [Finding("F1", ReviewSeverity.Major)], [], 1, null, false, belowBarFindings: below).Body
            .ShouldContain("1 more below this round's bar are kept in Antiphon.");
    }

    [Test]
    public void An_authored_template_still_wins_and_its_verdict_emoji_follows_the_layout_emoji()
    {
        var policy = new ReviewPolicySettings { SummaryShape = "layout", SummaryLayout = new() { Emoji = new() { Major = "🟠" } } };
        var walk = Walk(policy);
        var node = walk.Workflow.Node("publish")!;
        var body = ReviewSummaryRenderer.Render(walk, node, null, null, [Finding("F1", ReviewSeverity.Major)], [], 0, null, false,
            templateOverride: ("{{verdict.emoji}} {{verdict.label}} {{pr.number}} {{repo}}\n\n{{findings}}\n", "test")).Body;
        body.ShouldStartWith("🟠 MAJOR #7 acme&#47;widgets\n\nFindings:");
    }

    [Test]
    public void The_issue_template_folds_its_findings_under_the_one_folded_block_rule_of_CARD_2501()
    {
        // GitHub #278 point 5 is served by CARD-2501's folded block: one <details><summary>LINE</summary> around the coverage slot.
        ReviewSummaryTemplate.TryParse("<details><summary>Antiphon review · round {{round}} · {{cost.total}}</summary>\n\n{{findings}}\n\n</details>\n", null, out _)
            .ShouldBeTrue("the issue's own template");
        ReviewSummaryTemplate.TryParse("<details open><summary>x</summary>\n\n<details><summary>y</summary>\n\n{{defaultBody}}\n\n</details>\n</details>\n", null, out _)
            .ShouldBeFalse("nested blocks: only one fold, opened exactly as <details><summary>");
        ReviewSummaryTemplate.TryParse("<details hidden><summary>x</summary>\n\n{{findings}}\n\n</details>\n", null, out _).ShouldBeFalse("an attribute");
        ReviewSummaryTemplate.TryParse("<details><summary>\n\n{{findings}}\n\n</summary></details>\n", null, out _).ShouldBeFalse("inside the summary");
        ReviewSummaryTemplate.TryParse("<div><details><summary>x</summary>\n\n{{findings}}\n\n</details></div>\n", null, out _).ShouldBeFalse("inside a div");
        ReviewSummaryTemplate.TryParse("<details><summary>x</summary>\n{{findings}}\n</details>\n", null, out _).ShouldBeFalse("no blank line: raw HTML text");
    }

    [Test]
    public void The_approval_and_gate_comments_take_their_own_title_and_sections()
    {
        var policy = new ReviewPolicySettings
        {
            SummaryShape = "layout",
            SummaryLayout = new()
            {
                Approval = new() { Title = "{{verdict.emoji}} {{verdict.label}} round {{round}}{{#if counts.open}} over {{counts.open}} advice{{/if}}", Sections = ["advice", "approval"] },
                Gate = new() { Collapsed = false, Title = "{{verdict.emoji}} {{verdict.label}} · {{human.reasons}} · {{gate.kind}}", Sections = ["humanReasons", "waiting"] },
            },
        };
        var walk = Walk(policy);
        var approval = ReviewDecideSteps.ApprovalBodyFor(walk, policy, [Finding("F2", ReviewSeverity.Minor, title: "a </details> b")], "No person needed.",
            null, null, null, false);
        approval.ShouldBe("<details><summary>✅ APPROVED round 2 over 1 advice</summary>\n\n"
            + "Approved over these open findings, below the approval bar (advice, not blocking):\n- F2 minor · `path:3`: a <" + Zw + "/details> b\n\n"
            + "Approved by Antiphon: round 2 is clean and no rule needs a human.\n\n</details>\n");

        var facts = new GateSummaryFacts(2, 3, ReviewGateKind.ApprovalGate, ["the PR is large (size XL, LargeSizes)", "check DATA_CHECK requires a human"],
            "acme/payments", RunUrl, [], [], "Lease fix", "acme/widgets #7")
        { Layout = true, LayoutSettings = policy.SummaryLayout, Repo = "acme/widgets", PrNumber = 7 };
        ReviewGateSummary.Render(null, facts, new List<string>()).ShouldBe(
            "👤 HUMAN REQUIRED · XL size; DATA&#95;CHECK check · approval gate\n\n"
            + "A human approval is still required because:\n- the PR is large &#40;size XL&#44; LargeSizes&#41;\n- check DATA&#95;CHECK requires a human\n\n"
            + $"Waiting on @acme/payments. [Open the gate in Antiphon](<{RunUrl}>)\n");
        ReviewGateSummary.Render(null, facts with { OpenSeverities = [ReviewSeverity.Blocker], OpenKeys = ["F1"] }, new List<string>())
            .ShouldStartWith("❌ BLOCKERS", Case.Sensitive, "a blocker comes before a person required");
    }

    [Test]
    public async Task A_personal_layout_is_checked_before_it_is_saved_and_null_clears_it()
    {
        var store = new Preferences();
        var service = new ReviewPreferenceService(new ReviewViewer("lee", null, [], new HashSet<string>(StringComparer.Ordinal)), store,
            new FakeTimeProvider(Now));
        (await Should.ThrowAsync<BadRequestException>(() => service.SetSummaryLayoutAsync(new("sections: [overview]"), CancellationToken.None)))
            .Message.ShouldContain("must name findings");
        store.Saved.ShouldBeNull();

        (await service.SetSummaryLayoutAsync(new("title: \"{{round}}\"\r\n"), CancellationToken.None)).SummaryLayout.ShouldBe("title: \"{{round}}\"");
        (await service.SetSummaryLayoutAsync(new("  "), CancellationToken.None)).SummaryLayout.ShouldBeNull();
    }

    private sealed class Preferences : IReviewUserPreferenceStore
    {
        public string? Saved { get; private set; }

        public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) => Task.FromResult<ReviewUserPreference?>(null);

        public Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct)
        {
            Saved = summaryLayout;
            return Task.FromResult(new ReviewUserPreference { Login = login, SummaryLayout = summaryLayout, UpdatedAt = now });
        }

        public Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static ReviewFinding Finding(string key, ReviewSeverity severity, string title = "kept", string path = "path") =>
        new() { Key = key, Severity = severity, FilePath = path, LineStart = 3, Title = title };

    private static string Render(ReviewWalk walk, IReadOnlyList<ReviewFinding> inline, string? fixCheck = null, string? carried = null) =>
        ReviewSummaryRenderer.Render(walk, walk.Workflow.Node("publish")!, null, null, inline, [], 0, null, false, fixCheck: fixCheck, carried: carried).Body;

    /// <summary>A round-2 run at iteration 3 of acme/widgets #7 whose stored node usage totals $0.44, as in <see cref="ReviewCompactSummaryTests"/>.</summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = PublicBaseUrl }))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = now.AddSeconds(-45) };
        var run = new ReviewRun
        {
            Id = RunId, Round = 2, StartedAt = now.AddSeconds(-192),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix", PrNumber = 7 },
            Iterations = [new() { Iteration = 1, Round = 1 }, new() { Iteration = 2, Round = 2 }, current],
            Nodes =
            [
                Usage("categorise", 1, 1, 0.0003m, "actual"),
                Usage("reviewer", 1, 2, 0.02m, "api-equivalent"),
                Usage("reviewer", 2, 3, 0.02m, "api-equivalent"),
                Usage("verify", 3, 4, 0.3997m, "actual"),
            ],
        };
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }

    private static ReviewNodeExecution Usage(string nodeId, int iteration, int sequence, decimal cost, string basis) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Model = "scripted", InputTokens = 100, OutputTokens = 10, CostUsd = cost, CostBasis = basis,
    };
}
