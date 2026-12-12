using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #94: regression eval cases, scoring and the baseline diff.</summary>
[Category("Unit")]
public class ReviewEvalsTests
{
    private const string Case = """
        host: GitHub
        repo: acme/widgets
        prNumber: 7
        expect:
          mustFind:
            - file: src/Sync.cs
              lines: [38, 45]
              phrases: [aborts]
              minSeverity: major
          mustNotPost:
            - file: src/Sync.cs
              phrases: [naming]
          categories: [reliability]
          selectIncludes: [SEED-0001]
          maxPosted: 2
        """;

    [Test]
    public void Verify_expectations_distinguish_summary_only_from_dropped_and_missing_candidates()
    {
        var c = ReviewEvals.Parse("""
            expect:
              verify:
                - file: Sync.cs
                  title: aborts the loop
                  outcome: summary-only
            """);
        var run = Run() with { VerifyDecisions = [new("src/Sync.cs", 40, "One failed call aborts the loop", "summary-only")] };
        ReviewEvals.Score(c, run).Passed.ShouldBeTrue();
        ReviewEvals.Score(c, run with { VerifyDecisions = [run.VerifyDecisions[0] with { Outcome = "dropped" }] })
            .Passed.ShouldBeFalse();
        ReviewEvals.Score(c, run with { VerifyDecisions = [] }).Passed.ShouldBeFalse();
    }

    [Test]
    public void A_case_parses_and_a_matching_run_passes_with_full_recall_and_no_noise()
    {
        var c = ReviewEvals.Parse(Case);
        c.Name = "loop-abort";
        c.PrNumber.ShouldBe(7);
        c.Expect.MustFind.ShouldHaveSingleItem().Lines.ShouldBe([38, 45]);

        var score = ReviewEvals.Score(c, Run(new ReviewEvalFinding("F1", "src/Sync.cs", 40, ReviewSeverity.Major, "One failed call aborts the loop", "", true)));

        score.Passed.ShouldBeTrue(string.Join("; ", score.Checks.Where(x => !x.Passed).Select(x => $"{x.Expectation}: {x.Detail}")));
        score.Recall.ShouldBe(1.0);
        score.Noise.ShouldBe(0);
    }

    [Test]
    public void A_miss_a_forbidden_post_and_noise_fail_and_the_diff_names_regressions()
    {
        var c = ReviewEvals.Parse(Case);
        c.Name = "loop-abort";
        var good = ReviewEvals.Score(c, Run(new ReviewEvalFinding("F1", "src/Sync.cs", 40, ReviewSeverity.Major, "aborts the loop", "", true)));
        var bad = ReviewEvals.Score(c, Run(
            new ReviewEvalFinding("F1", "src/Sync.cs", 40, ReviewSeverity.Minor, "aborts the loop", "", true),
            new ReviewEvalFinding("F2", "src/Sync.cs", 12, ReviewSeverity.Nit, "Odd naming", "", true)));

        bad.Passed.ShouldBeFalse();
        bad.Recall.ShouldBe(0.0, "a minor is below minSeverity major");
        bad.Noise.ShouldBe(2);
        bad.Checks.Single(x => x.Expectation.StartsWith("must not post", StringComparison.Ordinal)).Passed.ShouldBeFalse();

        var diff = ReviewEvals.Diff(ReviewEvals.Summarise("new", "s", [bad]), ReviewEvals.Summarise("old", "s", [good])).ShouldHaveSingleItem();
        diff.Regressions.ShouldContain(r => r.StartsWith("must find src/Sync.cs:38-45", StringComparison.Ordinal));
        diff.Improvements.ShouldBeEmpty();
    }

    [Test]
    public void A_running_run_is_pending_and_the_trigger_round_trips()
    {
        var c = ReviewEvals.Parse(Case);
        ReviewEvals.Score(c, Run() with { Status = ReviewRunStatus.Running }).State.ShouldBe("pending");
        ReviewEvals.Score(c, null).State.ShouldBe("missing");
        ReviewEvals.ParseTrigger(ReviewEvals.Trigger("abc123def456", "core", "loop-abort")).ShouldBe(("abc123def456", "core", "loop-abort"));
        ReviewEvals.ParseTrigger("manual").ShouldBeNull();
        ReviewEvals.Trigger("abc123def456", "s", new string('x', ReviewEvals.MaxSuiteCaseLength - 2)).Length.ShouldBe(64);
    }

    [Test]
    public async Task Retained_artifact_bundle_replays_the_existing_grader_without_a_database_or_provider()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var suite = root.CreateSubdirectory("core");
            await File.WriteAllTextAsync(Path.Combine(suite.FullName, "loop-abort.yaml"), Case + "\n" + """
                  verify:
                    - file: Sync.cs
                      title: aborts the loop
                      outcome: summary-only
                """);
            var configured = Options.Create(new ReviewSettings { EvalSuitesPath = root.FullName });
            var retention = Options.Create(new ReviewArtifactSettings { Path = root.FullName, MaxBytes = 1024 });
            var artifacts = new FileReviewArtifactStore(retention, TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
            var grader = new ReviewEvalService(null!, null!, null!, new("tester", null, []),
                new ReviewReadScope(null!, configured, null!), null!, configured);
            var state = Run(new ReviewEvalFinding("F1", "src/Sync.cs", 40, ReviewSeverity.Major,
                "One failed call aborts the loop", new string('x', 1400), true)) with
            {
                VerifyDecisions = [new("src/Sync.cs", 40, "One failed call aborts the loop", "summary-only")],
                SavedUsd = 0.03m,
            };
            var location = new ReviewArtifactLocation(state.RunId, Guid.NewGuid(), 1, DateTime.UtcNow);
            var ct = CancellationToken.None;
            await ReviewEvalArtifactReplay.SaveAsync(artifacts, location, state, exclude: false, ct);
            (await artifacts.ListAsync(location, ct)).Count(p => ReviewArtifactParts.IsEvalChunk(p.Part)).ShouldBe(2);
            var restored = await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude: false, ct);
            restored.ShouldNotBeNull();
            var bundle = new ReviewEvalArtifactBundle(1, "eval123", "core", [new("loop-abort", restored)]);
            var serialized = JsonSerializer.Serialize(bundle);
            var replay = grader.Replay(JsonSerializer.Deserialize<ReviewEvalArtifactBundle>(serialized)!);
            var expected = ReviewEvals.Summarise("eval123", "core",
                [ReviewEvals.Score(ReviewEvals.Load(root.FullName, "core").Single(), state)]);
            JsonSerializer.Serialize(replay).ShouldBe(JsonSerializer.Serialize(expected));
            replay.Cases.Single().Passed.ShouldBeTrue();
            (await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude: true, ct)).ShouldBeNull();

            await ReviewEvalArtifactReplay.SaveAsync(artifacts, location, state, exclude: true, ct);
            var safe = await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude: true, ct);
            safe.ShouldNotBeNull();
            safe.Findings.Single().Title.ShouldBeEmpty();
            safe.Findings.Single().Body.ShouldBeEmpty();
            safe.VerifyDecisions.Single().Title.ShouldBeEmpty();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static ReviewEvalRunState Run(params ReviewEvalFinding[] findings) =>
        new(Guid.NewGuid(), ReviewRunStatus.AwaitingFixes, ["reliability"], ["SEED-0001"], findings, 0.12m);

    [Test]
    public void A_misspelt_minSeverity_is_refused_at_load_naming_the_field()
    {
        // CARD-2214 (GitHub #94): an unknown severity used to be ignored, so the expectation passed vacuously.
        var root = Path.Combine(Path.GetTempPath(), "antiphon-evals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "core"));
        try
        {
            File.WriteAllText(Path.Combine(root, "core", "loop-abort.yaml"), Case);
            ReviewEvals.Load(root, "core").ShouldHaveSingleItem().Expect.MustFind.ShouldHaveSingleItem().MinSeverity.ShouldBe("major");

            File.WriteAllText(Path.Combine(root, "core", "typo.yaml"), Case.Replace("minSeverity: major", "minSeverity: majr"));
            var refused = Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core"));
            refused.ParamName.ShouldBe("typo.expect.mustFind[0].minSeverity");
            refused.Message.ShouldContain("'majr'");

            File.WriteAllText(Path.Combine(root, "core", "typo.yaml"), Case.Replace("minSeverity: major", "minSeverity: 7"));
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("typo.expect.mustFind[0].minSeverity",
                "a number is not a severity name");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// GitHub #155: an expectation states where the finding should be placed; the eval scores the placement decision apart from
    /// finding it (a below-bar finding is found but misplaced), names the score that decided it, and sums placements per eval.
    /// </summary>
    [Test]
    public void Placement_expectations_score_the_placement_decision_and_name_the_deciding_score()
    {
        var c = ReviewEvals.Parse("""
            expect:
              mustFind:
                - file: src/Sync.cs
                  phrases: [aborts]
                  placement: inline
                - file: src/Lease.cs
                  phrases: [twice]
                  placement: posted
                - file: src/Cache.cs
                  phrases: [stale]
                  placement: below-bar
            """);
        var aborts = new ReviewEvalFinding("F1", "src/Sync.cs", 40, ReviewSeverity.Major, "One failed call aborts the loop", "", false)
            { Placement = "below-bar", PlacedBy = "reviewer", Confidence = 0.4, Facts = 0.86 };
        var twice = new ReviewEvalFinding("F2", "src/Lease.cs", 12, ReviewSeverity.Minor, "Released twice", "", true)
            { Placement = "summary", PlacedBy = "facts", Confidence = 0.35, Facts = 0.82 };
        var stale = new ReviewEvalFinding("F3", "src/Cache.cs", 7, ReviewSeverity.Nit, "A stale entry", "", false)
            { Placement = "below-bar", PlacedBy = "reviewer", Confidence = 0.3 };

        var score = ReviewEvals.Score(c, Run(aborts, twice, stale));
        score.Checks.Single(k => k.Expectation.StartsWith("must find src/Sync.cs", StringComparison.Ordinal)).Passed
            .ShouldBeTrue("with a placement the finding is found even below the bar");
        var misplaced = score.Checks.Single(k => k.Expectation == "place src/Sync.cs \"aborts\" inline");
        misplaced.Passed.ShouldBeFalse();
        misplaced.Detail.ShouldBe("F1 below-bar by reviewer (facts 0.86, reviewer 0.40)");
        score.Checks.Single(k => k.Expectation == "place src/Lease.cs \"twice\" posted").Passed.ShouldBeTrue("summary is posted");
        score.Checks.Single(k => k.Expectation == "place src/Cache.cs \"stale\" below-bar").Passed.ShouldBeTrue();
        score.Placement.ShouldBe(new ReviewEvalPlacement(3, 2, 1));
        score.Passed.ShouldBeFalse();

        var fixedRun = ReviewEvals.Score(c, Run(aborts with { Placement = "inline", PlacedBy = "facts", Posted = true }, twice, stale));
        fixedRun.Passed.ShouldBeTrue();
        fixedRun.Placement.ShouldBe(new ReviewEvalPlacement(3, 3, 2));
        ReviewEvals.Diff(ReviewEvals.Summarise("e2", "core", [fixedRun]), ReviewEvals.Summarise("e1", "core", [score])).ShouldHaveSingleItem()
            .Improvements.ShouldBe(["place src/Sync.cs \"aborts\" inline"]);

        var total = ReviewEvals.Summarise("e1", "core", [score, fixedRun, ReviewEvals.Score(ReviewEvals.Parse(Case), Run())]);
        total.Placement.ShouldBe(new ReviewEvalPlacement(6, 5, 3));
        total.PlacementAccuracy.ShouldBe(0.8333);
        ReviewEvals.Score(c, Run(aborts with { Placement = null, PlacedBy = null, Confidence = null, Facts = null })).Checks
            .Single(k => k.Expectation.StartsWith("place src/Sync.cs", StringComparison.Ordinal)).Detail
            .ShouldBe("F1 placement not recorded", "a finding stored before GitHub #155 has no placement");
    }

    [Test]
    public void An_unknown_placement_or_one_on_must_not_post_is_refused_at_load()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-evals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "core"));
        try
        {
            File.WriteAllText(Path.Combine(root, "core", "typo.yaml"), Case.Replace("minSeverity: major", "minSeverity: major\n      placement: Inline"));
            var refused = Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core"));
            refused.ParamName.ShouldBe("typo.expect.mustFind[0].placement");
            refused.Message.ShouldContain("'Inline'");

            File.WriteAllText(Path.Combine(root, "core", "typo.yaml"), Case.Replace("phrases: [naming]", "phrases: [naming]\n      placement: summary"));
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("typo.expect.mustNotPost[0].placement");

            File.WriteAllText(Path.Combine(root, "core", "typo.yaml"), Case.Replace("minSeverity: major", "minSeverity: major\n      placement: below-bar"));
            ReviewEvals.Load(root, "core").ShouldHaveSingleItem().Expect.MustFind.ShouldHaveSingleItem().Placement.ShouldBe("below-bar");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>GitHub #94: a case that states a latency bound fails when the run is slower, including a missing timestamp.</summary>
    [Test]
    public void C2183_MaxLatencySeconds_fails_when_the_run_is_slower()
    {
        var bound = ReviewEvals.Parse("""
            expect:
              maxLatencySeconds: 30
            """);
        bound.Name = "bound";
        var score = ReviewEvals.Score(bound, Run() with { Status = ReviewRunStatus.Closed, LatencySeconds = 45 });
        score.Checks.ShouldContain(c => c.Expectation == "latency at most 30s" && !c.Passed && c.Detail == "45s");
        score.LatencySeconds.ShouldBe(45);

        var unrecorded = ReviewEvals.Score(bound, Run() with { Status = ReviewRunStatus.Closed });
        unrecorded.Checks.ShouldContain(c => c.Expectation == "latency at most 30s" && !c.Passed && c.Detail == "latency not recorded");

        var soft = ReviewEvals.Parse("""
            softExpect:
              maxLatencySeconds: 30
            """);
        var softScore = ReviewEvals.Score(soft, Run() with { Status = ReviewRunStatus.Closed, LatencySeconds = 45 });
        softScore.Passed.ShouldBeTrue();
        softScore.Checks.ShouldContain(c => c.Expectation == "soft: latency at most 30s" && !c.Passed && c.Detail == "45s");

        ReviewEvals.Problems("core", LatencyCase("expect", 0)).ShouldContain(p => p.Field == "bound.expect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("softExpect", 0)).ShouldContain(p => p.Field == "bound.softExpect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("expect", -1)).ShouldContain(p => p.Field == "bound.expect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("softExpect", -1)).ShouldContain(p => p.Field == "bound.softExpect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("expect", double.NaN)).ShouldContain(p => p.Field == "bound.expect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("softExpect", double.NaN)).ShouldContain(p => p.Field == "bound.softExpect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("expect", double.PositiveInfinity)).ShouldContain(p => p.Field == "bound.expect.maxLatencySeconds");
        ReviewEvals.Problems("core", LatencyCase("softExpect", double.PositiveInfinity)).ShouldContain(p => p.Field == "bound.softExpect.maxLatencySeconds");

        var root = Path.Combine(Path.GetTempPath(), "antiphon-evals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "core"));
        try
        {
            var path = Path.Combine(root, "core", "bound.yaml");
            File.WriteAllText(path, "expect:\n  maxLatencySeconds: 0\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.expect.maxLatencySeconds");
            File.WriteAllText(path, "softExpect:\n  maxLatencySeconds: 0\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.softExpect.maxLatencySeconds");
            File.WriteAllText(path, "expect:\n  maxLatencySeconds: -1\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.expect.maxLatencySeconds");
            File.WriteAllText(path, "softExpect:\n  maxLatencySeconds: -1\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.softExpect.maxLatencySeconds");
            File.WriteAllText(path, "expect:\n  maxLatencySeconds: .nan\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.expect.maxLatencySeconds");
            File.WriteAllText(path, "softExpect:\n  maxLatencySeconds: .nan\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.softExpect.maxLatencySeconds");
            File.WriteAllText(path, "expect:\n  maxLatencySeconds: .inf\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.expect.maxLatencySeconds");
            File.WriteAllText(path, "softExpect:\n  maxLatencySeconds: .inf\n");
            Should.Throw<ArgumentException>(() => ReviewEvals.Load(root, "core")).ParamName.ShouldBe("bound.softExpect.maxLatencySeconds");

            File.WriteAllText(path, "expect:\n  maxLatencySeconds: 30\n");
            ReviewEvals.Validate(root, "core").Cases.SelectMany(c => c.Warnings)
                .ShouldNotContain(w => w.Message.Contains("states no expectations", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>GitHub #94: under or equal to the bound passes, and a case that states no bound is not checked.</summary>
    [Test]
    public void C2183_MaxLatencySeconds_passes_when_the_run_is_faster()
    {
        var plain = ReviewEvals.Score(ReviewEvals.Parse(Case), Run() with { Status = ReviewRunStatus.Closed, LatencySeconds = 10 });
        plain.Checks.ShouldNotContain(c => c.Expectation.Contains("latency", StringComparison.Ordinal));

        var bound = ReviewEvals.Parse("""
            expect:
              maxLatencySeconds: 30
            """);
        var faster = ReviewEvals.Score(bound, Run() with { Status = ReviewRunStatus.Closed, LatencySeconds = 10 });
        faster.Checks.ShouldContain(c => c.Expectation == "latency at most 30s" && c.Passed && c.Detail == "10s");
        var equal = ReviewEvals.Score(bound, Run() with { Status = ReviewRunStatus.Closed, LatencySeconds = 30 });
        equal.Checks.ShouldContain(c => c.Expectation == "latency at most 30s" && c.Passed && c.Detail == "30s");
    }

    /// <summary>GitHub #94: a ceiling skip is not a pass, a failure, or a pending case. Closing a case still scores it.</summary>
    [Test]
    public void C2183_SkippedBudget_is_not_a_pass_or_a_failure()
    {
        var finished = ReviewEvals.Score(ReviewEvals.Parse(Case), Run() with { Status = ReviewRunStatus.Closed });
        finished.State.ShouldNotBe("skipped-budget");

        var skipped = ReviewEvals.Score(ReviewEvals.Parse("""
            expect:
              maxCostUsd: 1
            """), Run() with { Status = ReviewRunStatus.SkippedBudget, CostUsd = 0.25m });
        skipped.State.ShouldBe("skipped-budget");
        skipped.Checks.ShouldBeEmpty();
        skipped.Recall.ShouldBeNull();
        skipped.CostUsd.ShouldBe(0m);
        skipped.Passed.ShouldBeFalse();
        nameof(ReviewRunStatus.SkippedBudget).Length.ShouldBe(13);

        var summary = ReviewEvals.Summarise("e1", "core", [skipped]);
        summary.Passed.ShouldBe(0);
        summary.Failed.ShouldBe(0);
        summary.Pending.ShouldBe(0);
        summary.Skipped.ShouldBe(1);
    }

    private static ReviewEvalCase LatencyCase(string block, double value)
    {
        var expect = new ReviewEvalExpectations { MaxLatencySeconds = value };
        var c = new ReviewEvalCase { Name = "bound" };
        if (block == "softExpect")
            c.SoftExpect = expect;
        else
            c.Expect = expect;
        return c;
    }
}
