using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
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
/// GitHub #278 (CARD-2487): <c>Review:Policy:SummaryShape</c> <c>compact</c> folds the review summary, the bot approval and the gate round
/// summary into one <c>&lt;details&gt;</c> block: a server-written line (verdict emoji, an HTML link to the run, the round, the verdict, the
/// open counts and, with ShowCost, the cost), the whole default body inside and the GitHub #233 cost details nested last. Off (unset or
/// <c>default</c>) every body is byte for byte what it was. The walk's services hold only settings: no model call, no store.
/// </summary>
[Category("Unit")]
public class ReviewCompactSummaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string PublicBaseUrl = "https://antiphon.test";
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000002487");
    private const string GateUrl = "https://antiphon.test/reviews/00000000-0000-0000-0000-000000000278";

    [Test]
    public void Off_leaves_the_summary_the_approval_and_the_gate_bodies_byte_for_byte()
    {
        var nl = Environment.NewLine;
        foreach (var shape in new string?[] { null, "default", " Default " })
        {
            var plain = new ReviewPolicySettings { ShowCost = "footer" };
            var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = shape };
            Bytes(Render(Walk(policy), [Finding("F1", ReviewSeverity.Major)])).ShouldBe(Bytes(Render(Walk(plain), [Finding("F1", ReviewSeverity.Major)])),
                $"SummaryShape '{shape}'");
            Render(Walk(policy), [Finding("F1", ReviewSeverity.Major)]).ShouldStartWith($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:");

            var walk = Walk(policy);
            var footer = ReviewRunUsage.FooterFor(walk, policy, "approval");
            Bytes(ReviewDecideSteps.ApprovalBodyFor(walk, policy, [Finding("F2", ReviewSeverity.Minor)], "No person needed.", null, null, null, false))
                .ShouldBe(Bytes(ReviewDecideSteps.ApprovalBody(2, [Finding("F2", ReviewSeverity.Minor)], "No person needed.", footer)));
        }

        var facts = Gate();
        Bytes(ReviewGateSummary.Render(null, facts, new List<string>())).ShouldBe(Bytes(ReviewGateSummary.DefaultBody(facts)));
    }

    [Test]
    public void Compact_summary_is_one_details_block_with_a_server_line_the_whole_body_inside_and_the_cost_details_nested_last()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = "compact" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var nl = Environment.NewLine;
        var footer = ReviewRunUsage.FooterFor(walk, policy, "publish", nl).ShouldNotBeNull();
        footer.ShouldContain("<details><summary>Cost and cache details</summary>");

        var body = Render(walk, [Finding("F1", ReviewSeverity.Major)]);

        body.ShouldBe(
            $"<details><summary>⚠️ <a href=\"{url}\">Antiphon review</a> · round 2 · majors · 1 open (1 major) · &#36;0.44</summary>{nl}{nl}"
            + $"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}"
            + $"{footer}{nl}{nl}</details>{nl}");
        var line = body[..body.IndexOf("</summary>", StringComparison.Ordinal)];
        line.ShouldNotContain("](", Case.Sensitive, "GitHub renders no Markdown link inside <summary>");
        line.ShouldNotContain("kept", Case.Sensitive, "nothing model-written is on the line");
    }

    [Test]
    public void The_verdict_emoji_follows_blocker_then_human_then_major_then_minor_or_nit_then_clean()
    {
        var policy = new ReviewPolicySettings { SummaryShape = "compact" };
        string Line(IReadOnlyList<ReviewFinding> findings, IReadOnlyList<ReviewCarriedFinding>? carried = null, string? fixCheck = null)
        {
            var body = Render(Walk(policy), findings, carried, fixCheck);
            body.ShouldStartWith("<details><summary>");
            return body["<details><summary>".Length..body.IndexOf("</summary>", StringComparison.Ordinal)];
        }

        Is(Line([Finding("F1", ReviewSeverity.Major), Finding("F2", ReviewSeverity.Blocker), Finding("F3", ReviewSeverity.Nit)]), "❌ ", " · round 2 · blockers · 3 open (1 blocker, 1 major, 1 nit)");
        Is(Line([Finding("F1", ReviewSeverity.Minor), Finding("F2", ReviewSeverity.Major)]), "⚠️ ", " · majors · 2 open (1 major, 1 minor)");
        Is(Line([Finding("F1", ReviewSeverity.Minor), Finding("F2", ReviewSeverity.Nit)]), "💬 ", " · minors only · 2 open (1 minor, 1 nit)");
        Is(Line([], fixCheck: "**Fix check** · F1 fixed"), "✅ ", " · no open findings · 0 open", "the cost is left out while ShowCost is off");
        Is(Line([], [new ReviewCarriedFinding("F9", 1, ReviewSeverity.Major, true, null, null, null)], "**Fix check** · F1 not fixed"), "⚠️ ", " · majors · 1 open (1 major)", "a finding still open from an earlier round counts");

        // A person is needed after any blocker and before any major: the gate's line.
        string GateLine(ReviewGateKind kind, params ReviewSeverity[] open)
        {
            var body = ReviewGateSummary.Render(null, Gate(kind, open, compact: true), new List<string>());
            return body["<details><summary>".Length..body.IndexOf("</summary>", StringComparison.Ordinal)];
        }

        GateLine(ReviewGateKind.ApprovalGate, ReviewSeverity.Major).ShouldBe(
            $"👤 <a href=\"{GateUrl}\">Antiphon review</a> · round 2 · human approval required · 1 open (1 major)");
        Is(GateLine(ReviewGateKind.ReviewGate), "👤 ", " · human review required · 0 open");
        Is(GateLine(ReviewGateKind.ReviewGate, ReviewSeverity.Blocker, ReviewSeverity.Major), "❌ ", " · blockers · 2 open (1 blocker, 1 major)");
    }

    [Test]
    public void The_cost_shows_only_when_ShowCost_shows_figures_and_without_a_public_url_the_name_is_plain_text()
    {
        var summary = Render(Walk(new() { SummaryShape = "compact", ShowCost = "summary" }), [Finding("F1", ReviewSeverity.Minor)]);
        summary.ShouldStartWith("<details><summary>💬 <a href=", Case.Sensitive);
        summary.ShouldContain(" · minors only · 1 open (1 minor) · &#36;0.44</summary>", Case.Sensitive);
        summary.ShouldNotContain("Cost and cache details", Case.Sensitive, "ShowCost summary adds no footer, so nothing is nested");

        var noUrl = Render(Walk(new() { SummaryShape = "compact" }, publicBaseUrl: null), [Finding("F1", ReviewSeverity.Minor)]);
        noUrl.ShouldStartWith("<details><summary>💬 Antiphon review · round 2 · minors only · 1 open (1 minor)</summary>", Case.Sensitive);

        ReviewCompactSummary.Line(("✅", "approved"), 1, ReviewCompactSummary.Counts.Of([]), "https://x.test/a\"b&c<d", null)
            .ShouldBe("✅ <a href=\"https://x.test/a&quot;b&amp;c&lt;d\">Antiphon review</a> · round 1 · approved · 0 open");
    }

    [Test]
    public void Compact_approval_is_a_check_line_with_the_advice_counts_the_body_inside_and_the_cost_details_nested()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = "compact" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();
        var advice = new[] { Finding("F2", ReviewSeverity.Minor) };
        var inner = ReviewDecideSteps.ApprovalBody(2, advice, "No person needed.");

        ReviewDecideSteps.ApprovalBodyFor(walk, policy, advice, "No person needed.", null, null, null, false).ShouldBe(
            $"<details><summary>✅ <a href=\"{url}\">Antiphon review</a> · round 2 · approved · 1 open (1 minor) · &#36;0.44</summary>\n\n"
            + $"{inner}\n\n{footer}\n\n</details>\n");
    }

    [Test]
    public void Compact_gate_summary_folds_the_default_body_and_a_template_keeps_its_own_shape()
    {
        var facts = Gate(compact: true) with { Cost = "&#36;1.00" };
        var body = ReviewGateSummary.Render(null, facts, new List<string>());
        body.ShouldBe(
            $"<details><summary>👤 <a href=\"{GateUrl}\">Antiphon review</a> · round 2 · human approval required · 0 open · &#36;1.00</summary>\n\n"
            + $"{ReviewGateSummary.DefaultBody(facts).Trim()}\n\n</details>\n");

        var warnings = new List<string>();
        ReviewGateSummary.Render("{{defaultBody}}", facts, warnings).ShouldBe(ReviewGateSummary.DefaultBody(facts).TrimEnd(),
            "an authored template keeps its shape and its defaultBody slot is the plain body");
        warnings.ShouldBeEmpty();
        ReviewGateSummary.Render("{{nope}}", facts, warnings).ShouldStartWith("<details><summary>👤 ", Case.Sensitive,
            "an unusable template falls back to the default body, which is compact");
    }

    [Test]
    public void The_setting_resolves_through_repo_entries_and_policy_layers_and_an_unknown_value_is_refused()
    {
        var finding = new[] { Finding("F1", ReviewSeverity.Major) };
        var org = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new ReviewPolicyLayerInput(ReviewPolicyLayering.OrgLayer, "acme", JsonNode.Parse("""{ "summaryShape": "compact" }""")!.AsObject(), Detail: "org acme")]);
        org.Warnings.ShouldBeEmpty();
        var layered = ReviewPolicyLayering.ToSettings(org.Policy);
        layered.SummaryShape.ShouldBe("compact");
        Render(Walk(layered), finding).ShouldStartWith("<details><summary>⚠️ ", Case.Sensitive, "an org layer turns it on for every repo");
        ReviewPolicyLayering.Tree(new ReviewPolicySettings()).ContainsKey("summaryShape")
            .ShouldBeFalse("unset, it is left out of the policy tree, so no policy hash moves");

        var repoOn = new ReviewPolicySettings { Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { SummaryShape = "compact" } } };
        Render(Walk(repoOn), finding).ShouldStartWith("<details><summary>", Case.Sensitive, "the repo entry turns it on");
        Render(Walk(repoOn, repo: "other/widgets"), finding).ShouldStartWith("**Antiphon review**", Case.Sensitive);
        var repoOff = new ReviewPolicySettings
        {
            SummaryShape = "compact", Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { SummaryShape = "default" } },
        };
        Render(Walk(repoOff), finding).ShouldStartWith("**Antiphon review**", Case.Sensitive, "the repo entry turns it off");

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
            {
                SummaryShape = "folded",
                Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/x"] = new() { SummaryShape = "tiny" } },
            })
            .ShouldBe([
                "Review:Policy:SummaryShape 'folded' is not default or compact.",
                "Review:Policy:Repos:acme/x:SummaryShape 'tiny' is not default or compact.",
            ]);
        var bad = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new ReviewPolicyLayerInput(ReviewPolicyLayering.OrgLayer, "acme", JsonNode.Parse("""{ "summaryShape": "folded" }""")!.AsObject(), Detail: "org acme")]);
        ReviewPolicyLayering.ToSettings(bad.Policy).SummaryShape.ShouldBeNull("a layer with an unknown shape is left out");
        bad.Warnings.ShouldNotBeEmpty();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static void Is(string line, string start, string end, string? why = null)
    {
        line.ShouldStartWith(start, Case.Sensitive, why);
        line.ShouldEndWith(end, Case.Sensitive, why);
    }

    private static ReviewFinding Finding(string key, ReviewSeverity severity) =>
        new() { Key = key, Severity = severity, FilePath = "path", LineStart = 3, Title = "kept" };

    private static GateSummaryFacts Gate(ReviewGateKind kind = ReviewGateKind.ApprovalGate, IReadOnlyList<ReviewSeverity>? open = null,
        bool compact = false) =>
        new(2, 3, kind, ["the PR is large (size XL, LargeSizes)"], "@acme/payments", GateUrl,
            (open ?? []).Select((_, i) => $"F{i + 1}").ToList(), [], "Release the lease", "acme/widgets #278")
        {
            Compact = compact,
            OpenSeverities = open ?? [],
        };

    private static string Render(ReviewWalk walk, IReadOnlyList<ReviewFinding> inline, IReadOnlyList<ReviewCarriedFinding>? carried = null,
        string? fixCheck = null)
    {
        var node = walk.Workflow.Node("publish")!;
        var carriedText = carried is null ? null : ReviewCarriedFindings.SummarySection(carried);
        return ReviewSummaryRenderer.Render(walk, node, null, null, inline, [], 0, null, false, fixCheck: fixCheck, carried: carriedText,
            carriedFindings: carried).Body;
    }

    /// <summary>
    /// A round-2 run at iteration 3 whose stored node usage totals $0.44 ($0.40 actual, $0.04 estimated), as in
    /// <see cref="ReviewCostSummaryTests"/>.
    /// </summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy, string repo = "acme/widgets", string? publicBaseUrl = PublicBaseUrl)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = publicBaseUrl }))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = now.AddSeconds(-45) };
        var run = new ReviewRun
        {
            Id = RunId, Round = 2, StartedAt = now.AddSeconds(-192),
            Subject = new ReviewSubject { Repo = repo, Title = "Lease fix" },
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
