using System.Text;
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
/// CARD-2501 (GitHub #278 point 5, the rest after 12a78ba197): an authored Publish or approval summary template may fold its coverage slot
/// into one <c>&lt;details&gt;</c> block whose <c>&lt;summary&gt;</c> line holds only authored text and server-written inline slots, and
/// both kinds take the <c>{{human.reasons}}</c> section slot. Model-written text inside the fold cannot end it early (the CARD-2487
/// inert encoding and fence closing); a template without a fold renders byte for byte as before. No model call, no database.
/// </summary>
[Category("Unit")]
public class ReviewSummaryTemplateFoldTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000002501");
    private static readonly string RunUrl = $"https://antiphon.test/reviews/{RunId:D}";

    /// <summary>CARD-2508: an inert details tag is the <c>&lt;</c> followed by a zero-width space.</summary>
    private const string Zw = "\u200B";

    private const string PublishFold = """
        <details><summary>{{verdict.emoji}} <a href="{{run.url}}">Antiphon review</a> · round {{round}} · {{verdict.label}} · {{counts.open}} open</summary>

        {{findings}}

        {{fixCheck}}

        {{stillOpen}}

        </details>

        """;

    private const string ApprovalFold = """
        <details><summary>{{verdict.emoji}} <a href="{{run.url}}">Antiphon review</a> · {{verdict.label}}</summary>

        {{defaultBody}}

        {{costDetails}}

        </details>

        """;

    /// <summary>A fix-check citation carrying a closing details tag, and a carried finding's detail that opens a fence it never closes.</summary>
    private const string FixCheck = "**Fix check**\n- F2 fixed at `a </details> b`";
    private const string Carried = "**Still open from earlier rounds** · F3 minor, not fixed: see\n```\nstill open";

    [Test]
    public void Publish_coverage_folds_into_a_details_block_and_model_text_cannot_end_it_early()
    {
        ReviewSummaryTemplate.TryParse(PublishFold, null, out _).ShouldBeTrue("the coverage slot may sit inside a server-lined fold");

        var walk = Walk(new());
        var body = Render(walk, PublishFold, FixCheck, Carried);

        body.ShouldBe($"""
            <details><summary>⚠️ <a href="{RunUrl}">Antiphon review</a> · round 2 · MAJOR · 1 open</summary>

            Findings:
            - **F1** major · path: kept

            **Fix check**
            - F2 fixed at `a <{Zw}/details> b`

            **Still open from earlier rounds** · F3 minor, not fixed: see
            ```
            still open
            ```

            </details>

            """.ReplaceLineEndings("\n"));
        ReviewCompactSummaryTests.ShouldBeOneFoldedBlock(body);
        walk.Warnings.ShouldBeEmpty();
    }

    [Test]
    public void Approval_coverage_folds_into_a_details_block_with_the_cost_details_nested()
    {
        ReviewSummaryTemplate.TryParse(ApprovalFold, null, out _, ReviewSummaryTemplateKind.Approval).ShouldBeTrue();
        ReviewSummaryTemplate.TryParse(ApprovalFold, null, out _, ReviewSummaryTemplateKind.Gate)
            .ShouldBeFalse("only Publish and approval bodies fold their coverage slot");

        const string details = "<details><summary>Cost and cache details</summary>\n\n- round 2\n\n</details>";
        var warnings = new List<string>();
        var body = ReviewGateSummary.RenderApproval(ApprovalFold, Facts(RunUrl, 1),
            "Approved by Antiphon: round 2 is clean and no rule needs a human.\n\nApproved over these open findings (advice):\n- F4 minor · `src/A.cs:3`: Rename </details> this",
            null, warnings, ("Cost up to approval: x\n\n" + details, details)).ShouldNotBeNull();

        body.ShouldBe($"""
            <details><summary>✅ <a href="{RunUrl}">Antiphon review</a> · APPROVED</summary>

            Approved by Antiphon: round 2 is clean and no rule needs a human.

            Approved over these open findings (advice):
            - F4 minor · `src/A.cs:3`: Rename <{Zw}/details> this

            <details><summary>Cost and cache details</summary>

            - round 2

            </details>

            </details>

            """.ReplaceLineEndings("\n"), "the server's balanced cost block stays a block; the model's lone tag is inert");
        ReviewCompactSummaryTests.ShouldBeOneFoldedBlock(body);
        warnings.ShouldBeEmpty();
    }

    [Test]
    public void A_fold_is_refused_unless_its_summary_line_is_server_written_and_it_wraps_the_coverage_alone()
    {
        string[] refused =
        [
            // A section slot on the summary line.
            "<details><summary>{{stillOpen}}</summary>\n\n{{findings}}\n\n</details>\n",
            // A tag that is not inline text on the summary line, a comment, a nested summary or details.
            "<details><summary><img src=\"x\"> review</summary>\n\n{{findings}}\n\n</details>\n",
            "<details><summary>review <!-- x --></summary>\n\n{{findings}}\n\n</details>\n",
            "<details><summary>a</summary><summary>b</summary>\n\n{{findings}}\n\n</details>\n",
            "<details><summary><details>x</summary>\n\n{{findings}}\n\n</details>\n",
            // An unclosed inline tag on the summary line.
            "<details><summary><b>review</summary>\n\n{{findings}}\n\n</details>\n",
            // No close, a close that is not alone on its line, another block nested inside, no blank line after the opening.
            "<details><summary>review</summary>\n\n{{findings}}\n",
            "<details><summary>review</summary>\n\n{{findings}}\n\n</details> trailing\n",
            "<details><summary>review</summary>\n\n<details><summary>inner</summary>\n\n{{findings}}\n\n</details>\n\n</details>\n",
            "<details><summary>review</summary>\n\n{{findings}}\n\n<details><summary>x</summary>\n\nmore\n\n</details>\n\n</details>\n",
            "<details><summary>review</summary>\n{{findings}}\n\n</details>\n",
            // An indented opening is not a fold.
            "  <details><summary>review</summary>\n\n{{findings}}\n\n</details>\n",
            // The opening line has more than the summary.
            "<details open><summary>review</summary>\n\n{{findings}}\n\n</details>\n",
            "<details><summary>review</summary> tail\n\n{{findings}}\n\n</details>\n",
        ];
        foreach (var template in refused)
        {
            ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeFalse(template);
            ReviewSummaryTemplate.TryParse(template.Replace("{{findings}}", "{{defaultBody}}"), null, out _, ReviewSummaryTemplateKind.Approval)
                .ShouldBeFalse(template);
        }

        ReviewSummaryTemplate.TryParse("<details><summary>review <b>{{round}}</b></summary>\n\n{{findings}}\n\n</details>\n", null, out _)
            .ShouldBeTrue("inline formatting tags around inline slots are allowed");
    }

    /// <summary>
    /// Off and unset: a template without a fold (here one that folds a non-coverage section itself, valid before CARD-2501) copies the same
    /// model-written text as written, with no inert encoding and no added fence, byte for byte.
    /// </summary>
    [Test]
    public void A_template_without_a_coverage_fold_renders_its_sections_as_written()
    {
        const string template = "{{findings}}\n\n<details><summary>More</summary>\n\n{{fixCheck}}\n\n{{stillOpen}}\n\n</details>\n";
        ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeTrue();

        var body = Render(Walk(new()), template, FixCheck, Carried);

        Encoding.UTF8.GetBytes(body).ShouldBe(Encoding.UTF8.GetBytes(
            "Findings:\n- **F1** major · path: kept\n\n<details><summary>More</summary>\n\n" + FixCheck + "\n\n" + Carried + "\n\n</details>\n"));
    }

    /// <summary>
    /// The card: the human verdict never shows on Publish, because the needs-human question runs after Publish. The slot is accepted, so one
    /// template text serves Publish and approval, and stays empty even when this iteration already recorded a needs-human verdict.
    /// </summary>
    [Test]
    public void Human_reasons_is_a_publish_section_slot_that_never_shows_the_human_verdict()
    {
        const string template = "{{findings}}\n\n{{human.reasons}}\n";
        ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeTrue();
        ReviewSummaryTemplate.TryParse("{{findings}} {{human.reasons}}\n", null, out _).ShouldBeFalse("a section slot stands alone");

        var walk = Walk(new());
        walk.Run.Nodes.Add(new()
        {
            Id = Guid.NewGuid(), NodeId = "needs-human-approval", Iteration = 3, Sequence = 5, Status = ReviewNodeStatus.Succeeded, Outcome = "yes",
            OutputJson = ReviewWalk.ToJson(new ApprovalVerdict(true, ["the PR is large (size L, LargeSizes)"], [])),
        });

        Render(walk, template).ShouldBe("Findings:\n- **F1** major · path: kept\n\n\n");
    }

    [Test]
    public void Human_reasons_is_an_approval_section_slot_listing_the_reasons_as_literal_text()
    {
        const string template = "{{defaultBody}}\n\n{{human.reasons}}\n";
        ReviewSummaryTemplate.TryParse(template, null, out _, ReviewSummaryTemplateKind.Approval).ShouldBeTrue();

        var warnings = new List<string>();
        ReviewGateSummary.RenderApproval(template, Facts(null, 0), "Approved.", null, warnings,
                humanReasons: ["the PR is large (size L, LargeSizes)", "check sql-safety requires a human"])
            .ShouldBe("Approved.\n\n- the PR is large &#40;size L&#44; LargeSizes&#41;\n- check sql&#45;safety requires a human\n");
        ReviewGateSummary.RenderApproval(template, Facts(null, 0), "Approved.", null, warnings)
            .ShouldBe("Approved.\n\n\n", "absent-safe: no recorded reasons leave the slot empty");
        warnings.ShouldBeEmpty();
    }

    /// <summary>GitHub #278: the approval's facts (round 2 at iteration 3 of acme/widgets #7, approved over <paramref name="open"/> minors).</summary>
    private static ApprovalSummaryFacts Facts(string? url, int open) => new(2, 3, "Lease fix", "acme/widgets #7", "acme/widgets", 7, url,
        new ReviewCompactSummary.Counts(0, 0, open, 0), 0, null, null);

    private static string Render(ReviewWalk walk, string template, string? fixCheck = null, string? carried = null)
    {
        var node = walk.Workflow.Node("publish")! with
        {
            Params = new Dictionary<string, object?> { ["summaryTemplate"] = template.ReplaceLineEndings("\n") },
        };
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, FilePath = "path", Title = "kept" };
        return ReviewSummaryRenderer.Render(walk, node, null, null, [finding], [], 0, null, false, fixCheck: fixCheck, carried: carried).Body;
    }

    /// <summary>A round-2 run at iteration 3 with a public run URL, its publish node running.</summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = "https://antiphon.test" }))
            .BuildServiceProvider();
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = Now.UtcDateTime.AddSeconds(-45) };
        var run = new ReviewRun
        {
            Id = RunId, Round = 2, StartedAt = Now.UtcDateTime.AddSeconds(-192),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix" },
            Iterations = [new() { Iteration = 1, Round = 1 }, new() { Iteration = 2, Round = 2 }, current],
            Nodes = [new() { Id = Guid.NewGuid(), NodeId = "publish", Iteration = 3, Sequence = 6, Status = ReviewNodeStatus.Running }],
        };
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }
}
