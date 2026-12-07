using Antiphon.Server.Application.Review;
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

    /// <summary>
    /// GitHub #193 (the issue's repro): a minor at an added line, facts 0.9 and worth 0.4 under WorthSummaryBelow 0.5, is in the
    /// summary because of the worth rule, so its details say that and not "outside this PR's diff", in both summary modes.
    /// </summary>
    [Test]
    public void An_in_diff_finding_the_worth_rule_demoted_names_the_worth_not_the_diff()
    {
        var minor = Major();
        minor.Severity = ReviewSeverity.Minor;
        minor.FilePath = "file.ts";
        minor.LineStart = 15;
        var verified = new Dictionary<string, ReviewVerification> { ["F1"] = new(0.9, 0.4, null, null) };
        foreach (var template in new[] { null, "{{findings}}" })
        {
            var body = Render(Policy(details: true), template, [minor], verification: verified);
            body.ShouldContain("  <details><summary>Not inline: the verifier rated it worth 0.40, below 0.50</summary>", Case.Sensitive, $"template {template}");
            body.ShouldNotContain("outside this PR's diff", Case.Sensitive, $"template {template}");
        }

        // A major is never demoted by worth, so the same score leaves the diff as its reason.
        Render(Policy(details: true), null, [Major()], verification: verified)
            .ShouldContain("<details><summary>Not inline: `src/Lease.cs:5` is outside this PR's diff</summary>");
    }

    /// <summary>GitHub #193: one test per reason. Each summary-only reason the author reads is the rule the run page names.</summary>
    [Test]
    public void Each_summary_only_reason_matches_the_run_page()
    {
        var policy = Policy(details: true);
        policy.Sarif = new ReviewSarifSettings { Placement = "summary" };

        var worth = Summary(ReviewSeverity.Minor);
        var worthVerification = new ReviewVerification(0.9, 0.4, null, null);
        Reason(worth, worthVerification).ShouldBe("the verifier rated it worth 0.40, below 0.50");
        Run(worth, worthVerification).ShouldContain("the verifier rated it worth 0.40, below 0.50");

        var analyzer = Summary(ReviewSeverity.Major);
        analyzer.Flags = [ReviewSarif.Group];
        Reason(analyzer).ShouldBe("analyzer findings are listed in the summary");
        Run(analyzer).ShouldContain("analyzer findings are set to the summary");
        Render(policy, null, [analyzer]).ShouldContain("<details><summary>Not inline: analyzer findings are listed in the summary</summary>");

        var outside = Summary(ReviewSeverity.Major);
        Reason(outside).ShouldBe("`src/Lease.cs:5` is outside this PR's diff");
        Run(outside).ShouldContain("its line is not in the diff and no proxy line took it");

        // Round 1 lists nits in the summary (nitsInline: false); a nit gets no details block, but the reason is still the nit rule.
        var nit = Summary(ReviewSeverity.Nit);
        Reason(nit, worthVerification).ShouldBe("this round lists nits in the summary");
        Run(nit, worthVerification).ShouldContain("the round lists nits in the summary");

        // With Sarif:Placement inline, an analyzer finding in the summary is there because of the diff.
        var inlinePolicy = Policy(details: true);
        ReviewFindingPlacementView.NotInlineReason(analyzer, inlinePolicy, null, "`src/Lease.cs:5`").ShouldEndWith("is outside this PR's diff");

        string Reason(ReviewFinding f, ReviewVerification? v = null) => ReviewFindingPlacementView.NotInlineReason(f, policy, v, "`src/Lease.cs:5`");
        string Run(ReviewFinding f, ReviewVerification? v = null) => ReviewFindingPlacementView.Describe(f, policy, v).Reason;
    }

    private static ReviewFinding Summary(ReviewSeverity severity)
    {
        var finding = Major();
        finding.Severity = severity;
        finding.Placement = ReviewPlacementNames.Summary;
        finding.Posted = true;
        return finding;
    }

    private static ReviewPolicySettings Policy(bool details) => new() { SummaryOnlyDetails = details };

    private static ReviewWalk Walk(ReviewPolicySettings policy, string repo)
    {
        var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        return new ReviewWalk(services, null!, null!, new ReviewRun { Round = 1, Subject = new ReviewSubject { Repo = repo } },
            new ReviewIteration { Iteration = 1 }, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
    }

    private static WorkflowNode Node(ReviewWalk walk, string? template)
    {
        var node = walk.Workflow.Node("publish")!;
        return template is null ? node : node with { Params = new Dictionary<string, object?> { ["summaryTemplate"] = template } };
    }

    private static string Render(ReviewPolicySettings policy, string? template, IReadOnlyList<ReviewFinding> summaryOnly, string repo = "acme/widgets",
        IReadOnlyDictionary<string, ReviewVerification>? verification = null)
    {
        var walk = Walk(policy, repo);
        return ReviewSummaryRenderer.Render(walk, Node(walk, template), null, null, [], summaryOnly, 0, null, false, verificationByFinding: verification)
            .Body.ReplaceLineEndings("\n");
    }
}
