using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #202: check ids in PR comments are links to the check's detail page (with its title at the first mention) when the instance
/// has a public base URL, and plain text without one; the detail page's pure parts: the instance view of a check, its purpose, its
/// recent runs and rates, and a run's context (why it was selected and its result).
/// </summary>
[Category("Unit")]
public class ReviewCheckLinksTests
{
    private const string BaseUrl = "https://antiphon.example";
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000000202");
    private const string Title = "Persistent data changes need a human";

    private static ReviewCheck Check(string source = "instance:checks/data.md") => new("DATA_CHECK", Title, "data", ReviewSeverity.Major, [], "active",
        true, new ReviewCheckTriggers(["db/**"], [], [], []), [],
        [
            new ReviewCheckSection("model", "Selector", "Does the change write persistent data?"),
            new ReviewCheckSection("model", "Prompt", "Look for migrations that drop data."),
            new ReviewCheckSection("humans", "Why", "Schema and data changes are hard to reverse.\nSee the runbook."),
        ], "abc123def4567890", source);

    private static ReviewCheckLinks Links() => ReviewCheckLinks.For(BaseUrl, RunId, [("DATA_CHECK", Title)])!;

    [Test]
    public void A_check_url_needs_a_public_base_url_and_escapes_the_id()
    {
        ReviewRunUrl.CheckUrl(BaseUrl + "/", "DATA_CHECK", RunId)
            .ShouldBe($"{BaseUrl}/review-checks/DATA_CHECK?run={RunId:D}");
        ReviewRunUrl.CheckUrl(BaseUrl, "a b/c").ShouldBe($"{BaseUrl}/review-checks/a%20b%2Fc");
        ReviewRunUrl.CheckUrl(null, "DATA_CHECK").ShouldBeNull();
        ReviewRunUrl.CheckUrl("http://localhost:5000", "DATA_CHECK").ShouldBeNull();
        ReviewCheckLinks.For("not a url", RunId).ShouldBeNull();
        // The run link is unchanged by the shared root.
        ReviewRunUrl.Create(BaseUrl + "/", RunId).ShouldBe($"{BaseUrl}/reviews/{RunId:D}");
    }

    [Test]
    public void A_gate_reason_links_the_check_and_names_its_title_at_the_first_mention_only()
    {
        var url = $"{BaseUrl}/review-checks/DATA_CHECK?run={RunId:D}";
        var reasons = ReviewGateSummary.Reasons(
            ["the PR is large (size XL, LargeSizes)", "check DATA_CHECK requires a human", "high-severity check DATA_CHECK was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)"],
            Links());

        var lines = reasons.Split('\n');
        lines[0].ShouldBe("- " + ReviewSummaryRenderer.Literal("the PR is large (size XL, LargeSizes)"));
        lines[1].ShouldBe($"- check [{ReviewSummaryRenderer.Literal("DATA_CHECK")}](<{url}>) ({Title}) requires a human");
        lines[2].ShouldBe($"- {ReviewSummaryRenderer.Literal("high-severity check")} [{ReviewSummaryRenderer.Literal("DATA_CHECK")}](<{url}>) was marked unverified "
            + ReviewSummaryRenderer.Literal("(HumanRequiredWhenUnverifiedHighSeverity)"));
    }

    [Test]
    public void Without_a_public_base_url_the_round_summary_keeps_the_plain_reasons()
    {
        var facts = new GateSummaryFacts(1, 1, ReviewGateKind.ApprovalGate, ["check DATA_CHECK requires a human"], null, null, [], []);
        ReviewGateSummary.DefaultBody(facts).ShouldContain("- " + ReviewSummaryRenderer.Literal("check DATA_CHECK requires a human") + "\n");

        var linked = ReviewGateSummary.DefaultBody(facts with { Checks = Links() });
        linked.ShouldContain($"(<{BaseUrl}/review-checks/DATA_CHECK?run={RunId:D}>) ({Title}) requires a human");
    }

    [Test]
    public void A_finding_thread_names_its_check_as_a_link_with_its_title()
    {
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, Title = "Drops a column", Body = "The migration drops data.", CheckId = "DATA_CHECK" };

        ReviewReviewSteps.CommentBody(finding, null).ShouldContain("_Check DATA_CHECK_");
        ReviewReviewSteps.CommentBody(finding, null, checkLinks: Links())
            .ShouldContain($"_Check [{ReviewSummaryRenderer.Literal("DATA_CHECK")}](<{BaseUrl}/review-checks/DATA_CHECK?run={RunId:D}>) ({Title})_");
    }

    [Test]
    public void The_instance_view_names_the_source_layer_its_file_hash_and_purpose()
    {
        var seeded = ReviewCheckDetails.Instance(Check("seed:tests/SEED-0001.md"), null);
        seeded.LayerKind.ShouldBe("system");
        seeded.Commit.ShouldBe(AntiphonVersion.Sha);
        seeded.File.ShouldBe("seed:tests/SEED-0001.md");
        seeded.From.ShouldBe("instance");
        seeded.Model.ShouldNotBeNull().ShouldContain("severity");

        var instance = ReviewCheckDetails.Instance(Check(), null);
        instance.LayerKind.ShouldBe("instance");
        instance.Layer.ShouldBe("instance");
        instance.Commit.ShouldBeNull();
        instance.PromptHash.ShouldBe("abc123def4567890");
        instance.RequiresHuman.ShouldBeTrue();
        instance.Purpose.ShouldBe("Schema and data changes are hard to reverse.");
        instance.Sections.Select(s => s.Name).ShouldBe(["Selector", "Prompt", "Why"]);
        instance.Text.ShouldContain("# @model: Prompt\nLook for migrations that drop data.");
    }

    [Test]
    public void Recent_runs_and_rates_count_selections_and_findings_per_run()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var outputs = new List<ReviewCheckOutputRow>
        {
            Selection(a, now.AddHours(-3), selected: true, "glob matched db/m.sql; applies p=0.91"),
            Selection(b, now.AddHours(-2), selected: true, "glob matched db/x.sql; applies p=0.80"),
            Selection(c, now.AddHours(-1), selected: false, "no trigger matched"),
        };
        var findings = new List<ReviewCheckFindingRow>
        {
            new(a, "F1", "Drops a column", ReviewSeverity.Major, ReviewFindingStatus.Dismissed, now.AddHours(-3)),
            new(a, "F2", "No down step", ReviewSeverity.Minor, ReviewFindingStatus.Fixed, now.AddHours(-3)),
        };
        var runs = new[] { a, b, c }.Select(id => new ReviewRun { Id = id, Subject = new ReviewSubject { Repo = "acme/widgets", PrNumber = 7, Title = "PR" } }).ToList();

        var (recent, stats) = ReviewCheckDetails.History("DATA_CHECK", outputs, findings, runs, 90);

        recent.Select(r => r.RunId).ShouldBe([c, b, a]);
        recent[0].Selected.ShouldBe(false);
        recent[2].Findings.ShouldBe(2);
        recent[2].Dismissed.ShouldBe(1);
        recent[2].Reason.ShouldBe("glob matched db/m.sql; applies p=0.91");
        stats.RunsSelected.ShouldBe(2);
        stats.RunsWithFindings.ShouldBe(1);
        stats.FindingRate.ShouldBe(0.5);
        stats.Findings.ShouldBe(2);
        stats.DismissalRate.ShouldBe(0.5);
    }

    [Test]
    public void A_runs_context_says_why_the_check_was_selected_and_what_its_reviewer_reported()
    {
        var run = new ReviewRun { Id = RunId, Subject = new ReviewSubject { Repo = "acme/widgets" } };
        run.Nodes.Add(new ReviewNodeExecution
        {
            RunId = RunId, NodeId = "select", Iteration = 1, Sequence = 3, Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new SelectOutput("instance", [],
                [new CheckSelection("DATA_CHECK", Title, "data", ReviewSeverity.Major, 0.91, true, "glob matched db/m.sql; applies p=0.91")])),
        });
        run.Nodes.Add(new ReviewNodeExecution
        {
            RunId = RunId, NodeId = "review", ItemKey = "data@deep", Iteration = 1, Sequence = 5, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [new("DATA_CHECK", "pass", "no data is dropped", [], 1)], null, [])),
        });

        var context = ReviewCheckDetails.RunContext("DATA_CHECK", run, []);

        context.Selected.ShouldBe(true);
        context.Trigger.ShouldBe("glob matched db/m.sql");
        context.Probability.ShouldBe(0.91);
        context.Result.ShouldBe("pass");
        context.ResultDetail.ShouldBe("no data is dropped");

        var other = ReviewCheckDetails.RunContext("OTHER_CHECK", run, []);
        other.Selected.ShouldBeNull();
        other.Result.ShouldBeNull();
    }

    private static ReviewCheckOutputRow Selection(Guid run, DateTime at, bool selected, string reason) =>
        new(run, 1, 2, at, ReviewWalk.ToJson(new SelectOutput("instance", [],
            [new CheckSelection("DATA_CHECK", Title, "data", ReviewSeverity.Major, selected ? 0.9 : null, selected, reason)])));
}
