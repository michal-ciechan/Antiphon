using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        var (d, e, f, g) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var outputs = new List<ReviewCheckOutputRow>
        {
            Selection(a, now.AddHours(-3), selected: true, "glob matched db/m.sql; applies p=0.91"),
            Selection(b, now.AddHours(-2), selected: true, "glob matched db/x.sql; applies p=0.80"),
            Selection(c, now.AddHours(-1), selected: false, "no trigger matched"),
            ShadowSelection(d, now.AddHours(-4), 1, 2, shadowSelected: true, selected: false, 0.91, "glob matched db/m.sql; applies p=0.91"),
            Collate(d, now.AddHours(-4), 1, 9,
                new ShadowCheckResult("shadow-data", "DATA_CHECK", "pass", "clean"),
                new ShadowCheckResult("shadow-data", "DATA_CHECK", "finding", "drops a column")),
            ShadowSelection(e, now.AddHours(-5), 1, 2, shadowSelected: false, selected: false, null, "no trigger matched"),
            new(f, 1, 2, now.AddHours(-6), LegacySelect),
            ShadowSelection(g, now.AddHours(-7), 1, 2, shadowSelected: true, selected: false, null, "glob matched db/m.sql; refused by every entry, included"),
            ShadowSelection(a, now.AddHours(-3).AddMinutes(-30), 1, 1, shadowSelected: true, selected: false, 0.91, "glob matched db/m.sql; applies p=0.91"),
            new(Guid.NewGuid(), 1, 1, now, "{"),
            new(Guid.NewGuid(), 1, 1, now, ""),
            Collate(e, now.AddHours(-5), 2, 9, new ShadowCheckResult("shadow-data", "DATA_CHECK", "unverified", "late")),
        };
        var findings = new List<ReviewCheckFindingRow>
        {
            new(a, "F1", "Drops a column", ReviewSeverity.Major, ReviewFindingStatus.Dismissed, now.AddHours(-3)),
            new(a, "F2", "No down step", ReviewSeverity.Minor, ReviewFindingStatus.Fixed, now.AddHours(-3)),
        };
        var runs = new[] { a, b, c, d, e, f, g }.Select(id => new ReviewRun { Id = id, Subject = new ReviewSubject { Repo = "acme/widgets", PrNumber = 7, Title = "PR" } }).ToList();

        var (recent, stats) = ReviewCheckDetails.History("DATA_CHECK", outputs, findings, runs, 90);

        recent.Select(r => r.RunId).ShouldBe([c, b, a, d, e, f, g]);
        recent[0].Selected.ShouldBe(false);
        recent[2].Findings.ShouldBe(2);
        recent[2].Dismissed.ShouldBe(1);
        recent[2].Reason.ShouldBe("glob matched db/m.sql; applies p=0.91");
        stats.RunsSelected.ShouldBe(2);
        stats.RunsWithFindings.ShouldBe(1);
        stats.FindingRate.ShouldBe(0.5);
        stats.Findings.ShouldBe(2);
        stats.DismissalRate.ShouldBe(0.5);
        stats.CandidateRate.ShouldBe(2.0 / 6.0);
        stats.ShadowRuns.ShouldBe(6);
        stats.ShadowCandidateRuns.ShouldBe(2);
        stats.ShadowSelectedRuns.ShouldBe(2);
        stats.ShadowSelectedRate.ShouldBe(1.0);
        stats.ShadowPass.ShouldBe(0);
        stats.ShadowFinding.ShouldBe(1);
        stats.ShadowUnverified.ShouldBe(0);
        stats.ShadowNotApplicable.ShouldBe(0);
        recent.Single(r => r.RunId == d).ShadowSelected.ShouldBe(true);
        recent.Single(r => r.RunId == e).ShadowSelected.ShouldBe(false);
        recent.Single(r => r.RunId == g).ShadowSelected.ShouldBe(true);
        recent.Single(r => r.RunId == a).ShadowSelected.ShouldBeNull();
        recent.Single(r => r.RunId == f).ShadowSelected.ShouldBeNull();
        ReviewCheckDetails.ShadowCheckSelection("DATA_CHECK").ShouldBe("{\"shadowChecks\":[{\"check\":\"DATA_CHECK\"}]}");

        var legacy = new List<ReviewCheckOutputRow> { new(f, 1, 2, now.AddHours(-6), LegacySelect) };
        var (_, legacyStats) = ReviewCheckDetails.History("DATA_CHECK", legacy, [], [], 90);
        legacyStats.CandidateRate.ShouldBeNull();
        legacyStats.ShadowFinding.ShouldBeNull();
        legacyStats.ShadowRuns.ShouldBeNull();

        recent.Single(r => r.RunId == b).ShadowSelected.ShouldBeNull();
        recent.Single(r => r.RunId == c).ShadowSelected.ShouldBeNull();
        var untouched = new ReviewCheckStats(90, 2, 1, 0.5, 2, 1, 0, 0.5);
        untouched.ShadowRuns.ShouldBeNull();
        untouched.ShadowCandidateRuns.ShouldBeNull();
        untouched.CandidateRate.ShouldBeNull();
        untouched.ShadowSelectedRuns.ShouldBeNull();
        untouched.ShadowSelectedRate.ShouldBeNull();
        untouched.ShadowPass.ShouldBeNull();
        untouched.ShadowFinding.ShouldBeNull();
        untouched.ShadowUnverified.ShouldBeNull();
        untouched.ShadowNotApplicable.ShouldBeNull();
        new ReviewCheckRecentRun(a, "acme/widgets", 7, "PR", "Closed", now, true, "reason", 0, 0).ShadowSelected.ShouldBeNull();

        var zeroCandidates = ReviewCheckDetails.History("DATA_CHECK",
            [ShadowSelection(Guid.NewGuid(), now, 1, 2, shadowSelected: false, selected: false, null, "no trigger matched")], [], [], 90).Stats;
        zeroCandidates.ShadowRuns.ShouldBe(1);
        zeroCandidates.ShadowCandidateRuns.ShouldBe(0);
        zeroCandidates.CandidateRate.ShouldBe(0.0);
        zeroCandidates.ShadowSelectedRate.ShouldBeNull();
        zeroCandidates.ShadowPass.ShouldBe(0);
        zeroCandidates.ShadowFinding.ShouldBe(0);
        zeroCandidates.ShadowUnverified.ShouldBe(0);
        zeroCandidates.ShadowNotApplicable.ShouldBe(0);

        var zeroSelected = ReviewCheckDetails.History("DATA_CHECK",
            [ShadowSelection(Guid.NewGuid(), now, 1, 2, shadowSelected: false, selected: false, 0.10, "glob matched db/m.sql; applies p=0.10")], [], [], 90).Stats;
        zeroSelected.CandidateRate.ShouldBe(1.0);
        zeroSelected.ShadowSelectedRuns.ShouldBe(0);
        zeroSelected.ShadowSelectedRate.ShouldBe(0.0);
        zeroSelected.ShadowPass.ShouldBe(0);
        zeroSelected.ShadowFinding.ShouldBe(0);
        zeroSelected.ShadowUnverified.ShouldBe(0);
        zeroSelected.ShadowNotApplicable.ShouldBe(0);

        var (u, n, m) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var outcomes = ReviewCheckDetails.History("DATA_CHECK",
        [
            ShadowSelection(u, now, 1, 2, shadowSelected: true, selected: false, 0.91, "glob matched db/m.sql; applies p=0.91"),
            Collate(u, now, 1, 9, new ShadowCheckResult("shadow-data", "data_check", "Unverified", "late")),
            ShadowSelection(n, now.AddMinutes(-1), 1, 2, shadowSelected: true, selected: false, 0.91, "glob matched db/m.sql; applies p=0.91"),
            Collate(n, now.AddMinutes(-1), 1, 9, new ShadowCheckResult("shadow-data", "DATA_CHECK", "n/a", "aside")),
            ShadowSelection(m, now.AddMinutes(-2), 1, 2, shadowSelected: true, selected: false, 0.91, "glob matched db/m.sql; applies p=0.91"),
            Collate(m, now.AddMinutes(-2), 1, 9, new ShadowCheckResult("shadow-data", "DATA_CHECK", "maybe", "unknown")),
        ], [], [], 90).Stats;
        outcomes.ShadowNotApplicable.ShouldBe(1);
        outcomes.ShadowUnverified.ShouldBe(1);
        outcomes.ShadowPass.ShouldBe(0);
        outcomes.ShadowFinding.ShouldBe(0);
        outcomes.ShadowRuns.ShouldBe(3);
        outcomes.CandidateRate.ShouldBe(1.0);
        outcomes.ShadowSelectedRate.ShouldBe(1.0);

        var (q, s, t) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var reasons = ReviewCheckDetails.History("DATA_CHECK",
        [
            ShadowSelection(q, now, 1, 2, shadowSelected: false, selected: false, null, "severity Major cannot clear round 1's bar (Major)"),
            ShadowSelection(s, now.AddMinutes(-1), 1, 2, shadowSelected: true, selected: false, null, "glob matched db/m.sql; shadow selection unavailable"),
            ShadowSelection(t, now.AddMinutes(-2), 1, 2, shadowSelected: true, selected: false, null, "glob matched db/m.sql; selection unavailable, included"),
        ], [], [], 90).Stats;
        reasons.CandidateRate.ShouldBe(2.0 / 3.0);
        reasons.ShadowRuns.ShouldBe(3);
        reasons.ShadowCandidateRuns.ShouldBe(2);
        reasons.ShadowSelectedRuns.ShouldBe(2);
        reasons.ShadowSelectedRate.ShouldBe(1.0);

        var cappedRun = Guid.NewGuid();
        var capped = ReviewCheckDetails.History("DATA_CHECK",
        [
            new ReviewCheckOutputRow(cappedRun, 1, 2, now, LegacySelect),
            Collate(cappedRun, now, 1, 9, new ShadowCheckResult("shadow-data", "DATA_CHECK", "finding", "drops a column")),
        ], [], [], 90).Stats;
        capped.ShadowRuns.ShouldBeNull();
        capped.CandidateRate.ShouldBeNull();
        capped.ShadowSelectedRate.ShouldBeNull();
        capped.ShadowFinding.ShouldBe(1);
        capped.ShadowPass.ShouldBe(0);
        capped.ShadowUnverified.ShouldBe(0);
        capped.ShadowNotApplicable.ShouldBe(0);
    }

    [Test]
    public async Task The_containment_read_is_bounded_at_500_rows_and_90_days()
    {
        var runId = Guid.Parse("00000000-0000-0000-0000-000000002373");
        var memory = new InMemoryReviewStore();
        memory.Runs.Add(new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "PR" },
            Status = ReviewRunStatus.Closed,
            UpdatedAt = new DateTime(2026, 12, 10, 11, 0, 0, DateTimeKind.Utc),
        });
        var recorded = new RecordingCheckStore(runId);
        var service = new ReviewCheckDetailService(
            null!,
            new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance),
            memory,
            recorded,
            new ReviewReadScope(null!, Options.Create(new ReviewSettings()), null!),
            new ReviewViewer("tester", null, []),
            Options.Create(new ReviewReviewerSettings()),
            new FixedUtc(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)));

        var detail = await service.GetAsync("SEED-0001", null, CancellationToken.None);

        var since = new DateTime(2026, 9, 11, 12, 0, 0, DateTimeKind.Utc);
        recorded.Outputs[0].Contained.ShouldBe(ReviewCheckDetails.CandidateSelection("SEED-0001"));
        recorded.Outputs[0].Take.ShouldBe(500);
        recorded.Outputs[0].Since.ShouldBe(since);
        recorded.Outputs.Select(o => (o.Contained, o.Kinds)).ShouldBe(
        [
            (ReviewCheckDetails.CandidateSelection("SEED-0001"), ReviewCheckRunKinds.Live),
            (ReviewCheckDetails.ShadowCheckSelection("SEED-0001"), ReviewCheckRunKinds.Live),
            (ReviewCheckDetails.CandidateSelection("SEED-0001"), ReviewCheckRunKinds.EvalOrDry),
        ]);
        recorded.Outputs.ShouldAllBe(o => o.Take == 500 && o.Since == since);
        recorded.Findings.Select(f => f.Kinds).ShouldBe([ReviewCheckRunKinds.Live, ReviewCheckRunKinds.EvalOrDry]);
        recorded.Findings.ShouldAllBe(f => f.Take == 500 && f.Since == since);
        detail.Stats.WindowDays.ShouldBe(90);
        detail.Stats.ShadowRuns.ShouldBe(1);
        detail.Stats.ShadowPass.ShouldBe(1);
        detail.Stats.CandidateRate.ShouldBe(1.0);
        detail.Stats.RunsSelected.ShouldBe(0);
        // GitHub #366: the eval run that forced SEED-0001 on is counted apart, not as a selection or a recent run.
        detail.Stats.EvalRuns.ShouldBe(1);
        detail.RecentRuns.Select(r => r.RunId).ShouldBe([runId]);
        detail.ConfigRunKind.ShouldBeNull("the instance catalogue gave the definition");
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

    private const string LegacySelect =
        """{"sources":"seed","problems":[],"candidates":[{"id":"DATA_CHECK","title":"t","category":"c","severity":"Major","probability":0.9,"selected":false,"reason":"no trigger matched"}]}""";

    private static ReviewCheckOutputRow Selection(Guid run, DateTime at, bool selected, string reason) =>
        new(run, 1, 2, at, ReviewWalk.ToJson(new SelectOutput("instance", [],
            [new CheckSelection("DATA_CHECK", Title, "data", ReviewSeverity.Major, selected ? 0.9 : null, selected, reason)])));

    private static ReviewCheckOutputRow ShadowSelection(Guid run, DateTime at, int iteration, int sequence, bool shadowSelected, bool selected,
        double? probability, string reason, string id = "DATA_CHECK") =>
        new(run, iteration, sequence, at, ReviewWalk.ToJson(new SelectOutput("instance", [],
        [
            new CheckSelection(id, Title, "data", ReviewSeverity.Major, probability, selected, reason)
            {
                Shadow = true,
                ShadowSelected = shadowSelected,
            },
        ])));

    private static ReviewCheckOutputRow Collate(Guid run, DateTime at, int iteration, int sequence, params ShadowCheckResult[] checks) =>
        new(run, iteration, sequence, at, ReviewWalk.ToJson(new CollateOutput([], [], []) { ShadowChecks = checks }));

    private sealed class FixedUtc(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    private sealed class RecordingCheckStore(Guid runId) : IReviewCheckStore
    {
        /// <summary>GitHub #366: an eval run, newer than the live one, where an A/B variant selected SEED-0001.</summary>
        private static readonly Guid EvalRun = Guid.Parse("00000000-0000-0000-0000-000000003660");

        public List<(string Contained, DateTime Since, int Take, ReviewCheckRunKinds Kinds)> Outputs { get; } = [];
        public List<(DateTime Since, int Take, ReviewCheckRunKinds Kinds)> Findings { get; } = [];

        public Task<List<ReviewCheckFindingRow>> FindingsAsync(ReviewRunScope scope, string checkId, DateTime since, int take, ReviewCheckRunKinds kinds,
            CancellationToken ct)
        {
            Findings.Add((since, take, kinds));
            return Task.FromResult(kinds == ReviewCheckRunKinds.Live ? new List<ReviewCheckFindingRow>()
                : [new ReviewCheckFindingRow(EvalRun, "F1", "eval finding", ReviewSeverity.Major, ReviewFindingStatus.Open,
                    new DateTime(2026, 12, 10, 11, 30, 0, DateTimeKind.Utc))]);
        }

        public Task<List<ReviewCheckOutputRow>> OutputsContainingAsync(ReviewRunScope scope, string contained, DateTime since, int take,
            ReviewCheckRunKinds kinds, CancellationToken ct)
        {
            Outputs.Add((contained, since, take, kinds));
            if (kinds == ReviewCheckRunKinds.EvalOrDry)
            {
                return Task.FromResult(contained != ReviewCheckDetails.CandidateSelection("SEED-0001") ? new List<ReviewCheckOutputRow>()
                    : [ShadowSelection(EvalRun, new DateTime(2026, 12, 10, 11, 30, 0, DateTimeKind.Utc), 1, 2, shadowSelected: false, selected: true,
                        0.95, "forced active by the eval variant", "SEED-0001")]);
            }

            if (contained == ReviewCheckDetails.CandidateSelection("SEED-0001"))
            {
                return Task.FromResult(new List<ReviewCheckOutputRow>
                {
                    ShadowSelection(runId, new DateTime(2026, 12, 10, 11, 0, 0, DateTimeKind.Utc), 1, 2, shadowSelected: true, selected: false, 0.91,
                        "glob matched db/m.sql; applies p=0.91", "SEED-0001"),
                });
            }

            if (contained == ReviewCheckDetails.ShadowCheckSelection("SEED-0001"))
            {
                return Task.FromResult(new List<ReviewCheckOutputRow>
                {
                    Collate(runId, new DateTime(2026, 12, 10, 11, 0, 0, DateTimeKind.Utc), 1, 9,
                        new ShadowCheckResult("shadow-data", "SEED-0001", "pass", null)),
                });
            }

            return Task.FromResult(new List<ReviewCheckOutputRow>());
        }
    }
}
