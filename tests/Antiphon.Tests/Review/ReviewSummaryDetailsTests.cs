using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #92: a summary-only finding at minor or above is posted in full, folded, in the review summary.</summary>
[Category("Unit")]
public class ReviewSummaryDetailsTests
{
    private static ReviewFinding Major(string key = "F1", string? body = "The lease is usable before it holds the lock.\nTake it in the constructor.",
        string? suggestion = "_lock.Wait();") => new()
    {
        Key = key, Severity = ReviewSeverity.Major, FilePath = "src/Lease.cs", LineStart = 5, Title = "The constructor never takes the lock",
        Body = body ?? "", Suggestion = suggestion,
    };

    [Test]
    public void The_entry_has_the_reason_the_body_and_the_suggested_change()
    {
        var body = Render(Policy(details: true), null, [Major()]);
        body.ShouldContain("""
            Listed here only:
            - F1 major · `src/Lease.cs:5`: The constructor never takes the lock
              <details><summary>Not inline: `src/Lease.cs:5` is outside this PR's diff</summary>

              The lease is usable before it holds the lock.
              Take it in the constructor.

              Suggested change:
              ```
              _lock.Wait();
              ```

              </details>
            """.ReplaceLineEndings("\n"), Case.Sensitive, "the literal takes the checkout's line endings; the summary uses LF");
    }

    [Test]
    public void A_nit_stays_one_line_and_with_the_setting_off_the_summary_is_the_old_one()
    {
        var nit = Major("F2");
        nit.Severity = ReviewSeverity.Nit;
        var on = Render(Policy(details: true), null, [nit]);
        on.ShouldEndWith("Listed here only:\n- F2 nit · `src/Lease.cs:5`: The constructor never takes the lock\n");
        on.ShouldNotContain("<details>");

        var off = Render(Policy(details: false), null, [Major()]);
        off.ShouldEndWith("Listed here only:\n- F1 major · `src/Lease.cs:5`: The constructor never takes the lock\n");
        off.ShouldNotContain("<details>");
    }

    [Test]
    public void A_repo_override_wins_over_the_instance_setting()
    {
        var policy = Policy(details: true);
        policy.Repos["acme/quiet"] = new() { SummaryOnlyDetails = false };
        Render(policy, null, [Major()], repo: "acme/quiet").ShouldNotContain("<details>");
        Render(policy, null, [Major()], repo: "acme/widgets").ShouldContain("<details>");
        var off = Policy(details: false);
        off.Repos["acme/loud"] = new() { SummaryOnlyDetails = true };
        Render(off, null, [Major()], repo: "acme/loud").ShouldContain("<details>");
    }

    /// <summary>
    /// The fix: a suggestion is fenced with more backticks than it holds, so a ``` line in it cannot close the fence and let raw
    /// markdown into the PR; in a custom template (literal mode) the body is escaped too, a <c>&lt;/details&gt;</c> included.
    /// </summary>
    [Test]
    public void A_suggestion_or_body_holding_a_fence_or_a_details_close_cannot_escape_the_entry()
    {
        var hostile = Major(body: "Body ``` fence\n</details>\n# body heading", suggestion: "x = 1;\n```\n# injected heading\n</details>\n@someone");
        foreach (var template in new[] { null, "{{findings}}" })
        {
            var body = Render(Policy(details: true), template, [hostile]);
            body.ShouldContain("  ````\n  x = 1;\n  ```\n  # injected heading\n  </details>\n  @someone\n  ````\n", Case.Sensitive, $"template {template}");
            var html = Markdig.Markdown.ToHtml(body);
            html.ShouldNotContain("<h1>injected heading</h1>", Case.Sensitive, $"template {template}");
            html.ShouldContain("# injected heading", Case.Sensitive, $"template {template}");
        }

        var literal = Render(Policy(details: true), "{{findings}}", [hostile]);
        literal.ShouldContain("  Body &#96;&#96;&#96; fence\n  &#60;&#47;details&#62;\n  &#35;&#8203; body heading\n");
        Markdig.Markdown.ToHtml(literal).ShouldNotContain("<h1>");
    }

    [Test]
    public void With_details_on_the_budget_keeps_whole_entries_and_marks_the_rest_omitted()
    {
        var findings = Enumerable.Range(1, 12).Select(i => Major($"F{i}", body: new string('b', 6_000), suggestion: new string('s', 1_000))).ToList();
        var walk = Walk(Policy(details: true), "acme/widgets");
        var rendered = ReviewSummaryRenderer.Render(walk, Node(walk, "{{unknown}}"), null, null, [], findings, 0, null, false);

        System.Text.Encoding.UTF8.GetByteCount(rendered.Body).ShouldBeLessThanOrEqualTo(ReviewSummaryRenderer.MaxCustomBodyBytes);
        rendered.SummaryOnlyCount.ShouldBeGreaterThan(0);
        rendered.SummaryOnlyCount.ShouldBeLessThan(findings.Count);
        rendered.Body.Split("<details>").Length.ShouldBe(rendered.SummaryOnlyCount + 1, "one fold per entry kept");
        rendered.Body.Split("</details>").Length.ShouldBe(rendered.SummaryOnlyCount + 1, "every kept fold is closed");
        rendered.Body.ShouldEndWith("_Some findings were omitted from this summary due to the size limit. View all findings in Antiphon._\n");
    }

    private static ReviewPolicySettings Policy(bool details) => new() { SummaryOnlyDetails = details };

    private static ReviewWalk Walk(ReviewPolicySettings policy, string repo)
    {
        var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        return new ReviewWalk(services, null!, new ReviewRun { Round = 1, Subject = new ReviewSubject { Repo = repo } },
            new ReviewIteration { Iteration = 1 }, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
    }

    private static WorkflowNode Node(ReviewWalk walk, string? template)
    {
        var node = walk.Workflow.Node("publish")!;
        return template is null ? node : node with { Params = new Dictionary<string, object?> { ["summaryTemplate"] = template } };
    }

    private static string Render(ReviewPolicySettings policy, string? template, IReadOnlyList<ReviewFinding> summaryOnly, string repo = "acme/widgets")
    {
        var walk = Walk(policy, repo);
        return ReviewSummaryRenderer.Render(walk, Node(walk, template), null, null, [], summaryOnly, 0, null, false).Body.ReplaceLineEndings("\n");
    }
}
