using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    public void C2860_Eval_validation_warns_for_deep_unknown_fields_within_the_yaml_budget()
    {
        static string Eval(int depth) => $"{Case}\nmetadata: {new string('[', depth - 1)}{new string(']', depth - 1)}";
        var root = Directory.CreateTempSubdirectory("antiphon-evals-");
        try
        {
            var suite = root.CreateSubdirectory("core");
            File.WriteAllText(Path.Combine(suite.FullName, "good.yaml"), Eval(128));
            File.WriteAllText(Path.Combine(suite.FullName, "bad.yaml"), Eval(129));
            var cases = ReviewEvals.Validate(root.FullName, "core").Cases;
            var good = cases.Single(c => c.Case == "good");
            good.Errors.ShouldBeEmpty();
            good.Warnings.ShouldContain(w => w.Field == "good.metadata");
            cases.Single(c => c.Case == "bad").Errors.ShouldHaveSingleItem().Message.ShouldContain("nests deeper than 128");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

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

    /// <summary>
    /// CARD-2183: a spend skip is finished. A head move does not requeue it or wake the executor, a merged or closed
    /// pull request does not overwrite it, and a round is refused. The poller does not count it as refreshed.
    /// </summary>
    [Test]
    public async Task C2183_SkippedBudget_stays_finished_when_the_head_moves_or_the_pr_ends(CancellationToken ct)
    {
        using var factory = new SkipFactory();
        var signal = factory.Services.GetRequiredService<ReviewExecutorSignal>();
        var failures = new List<string>();

        var polledHead = new string('a', 40);
        var polled = factory.Host.Open(218301, "skipped case", "author", new string('c', 40), polledHead, [], "");
        var polledId = await SeedSkippedAsync(factory, polled, ct);
        polled.Push(new string('b', 40), [], "");
        await signal.WaitAsync(TimeSpan.Zero, ct);
        var pass = await factory.Services.GetRequiredService<ReviewPoller>().PollRepositoryAsync(
            new ReviewPollingRepo { Repo = SkipFactory.Repo }, "test", ct);
        if (pass.Error is not null)
            failures.Add($"poll error: {pass.Error}");
        else
        {
            if (pass.RunsStarted != 0)
                failures.Add($"poll started {pass.RunsStarted}");
            if (pass.RunsRefreshed != 0)
                failures.Add($"poll refreshed {pass.RunsRefreshed}");
        }
        if (await StatusAsync(factory, polledId, ct) != ReviewRunStatus.SkippedBudget)
            failures.Add($"poll left status {await StatusAsync(factory, polledId, ct)}");
        if (await signal.WaitAsync(TimeSpan.Zero, ct))
            failures.Add("poll woke the executor");

        var movedHead = new string('d', 40);
        var moved = factory.Host.Open(218302, "skipped case", "author", new string('c', 40), new string('a', 40), [], "");
        var movedId = await SeedSkippedAsync(factory, moved, ct);
        moved.Push(movedHead, [], "");
        await signal.WaitAsync(TimeSpan.Zero, ct);
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
            await scope.ServiceProvider.GetRequiredService<ReviewService>().RefreshAsync(movedId, ct);
        if (await StatusAsync(factory, movedId, ct) != ReviewRunStatus.SkippedBudget)
            failures.Add($"head move left status {await StatusAsync(factory, movedId, ct)}");
        if (await IterationCountAsync(factory, movedId, ct) != 1)
            failures.Add($"head move started iteration {await IterationCountAsync(factory, movedId, ct)}");
        if (await signal.WaitAsync(TimeSpan.Zero, ct))
            failures.Add("head move woke the executor");

        await RecordEndAsync(factory, signal, failures, 218303, static pr => pr.Merge(), "merge", ct);
        await RecordEndAsync(factory, signal, failures, 218304, static pr => pr.Close(), "close", ct);

        var round = factory.Host.Open(218305, "skipped case", "author", new string('c', 40), new string('a', 40), [], "");
        var roundId = await SeedSkippedAsync(factory, round, ct);
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
        {
            var service = scope.ServiceProvider.GetRequiredService<ReviewService>();
            ConflictException? refused = null;
            try
            {
                await service.RequestRoundAsync(roundId, null, "ops", ct);
            }
            catch (ConflictException ex)
            {
                refused = ex;
            }
            if (refused is null)
                failures.Add("RequestRoundAsync did not refuse");
            else if (refused.Code != "review_run_finished")
                failures.Add($"RequestRoundAsync code {refused.Code}");

            ConflictException? closed = null;
            try
            {
                await service.CloseAsync(roundId, "stop", ct);
            }
            catch (ConflictException ex)
            {
                closed = ex;
            }
            if (closed is null)
                failures.Add("CloseAsync did not refuse");
            else if (closed.Code != "review_run_finished")
                failures.Add($"CloseAsync code {closed.Code}");
        }
        if (await StatusAsync(factory, roundId, ct) != ReviewRunStatus.SkippedBudget)
            failures.Add($"round left status {await StatusAsync(factory, roundId, ct)}");

        failures.ShouldBeEmpty();
    }

    private static async Task RecordEndAsync(SkipFactory factory, ReviewExecutorSignal signal, List<string> failures,
        int number, Action<ScriptedPr> end, string name, CancellationToken ct)
    {
        var pr = factory.Host.Open(number, "skipped case", "author", new string('c', 40), new string('a', 40), [], "");
        var id = await SeedSkippedAsync(factory, pr, ct);
        end(pr);
        var fresh = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, SkipFactory.Repo, number), ct);
        await signal.WaitAsync(TimeSpan.Zero, ct);
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
            await scope.ServiceProvider.GetRequiredService<ReviewService>().RefreshAsync(id, null, ct, fresh: fresh);
        await using var read = factory.Services.CreateAsyncScope();
        var row = await read.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking()
            .Where(run => run.Id == id).Select(run => new { run.Status, run.CostUsd }).SingleAsync(ct);
        var score = ReviewEvals.Score(ReviewEvals.Parse("""
            expect:
              maxCostUsd: 1
            """), new ReviewEvalRunState(id, row.Status, [], [], [], row.CostUsd));
        if (row.Status != ReviewRunStatus.SkippedBudget)
            failures.Add($"{name} left status {row.Status}");
        if (score.State != "skipped-budget")
            failures.Add($"{name} score state {score.State}");
        if (score.Passed)
            failures.Add($"{name} score passed");
        if (await signal.WaitAsync(TimeSpan.Zero, ct))
            failures.Add($"{name} woke the executor");
    }

    private static async Task<Guid> SeedSkippedAsync(SkipFactory factory, ScriptedPr pr, CancellationToken ct)
    {
        var now = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var runId = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(),
            Host = ReviewHost.GitHub,
            Repo = SkipFactory.Repo,
            PrNumber = pr.Number,
            Title = pr.Title,
            AuthorLogin = pr.Author,
            BaseRef = "main",
            HeadRef = $"fix/pr-{pr.Number}",
            BaseSha = pr.BaseSha,
            HeadSha = pr.HeadSha,
            ProviderRepositoryKey = SkipFactory.Identity.Key,
            CreatedAt = now,
        };
        var run = new ReviewRun
        {
            Id = runId,
            Subject = subject,
            SubjectId = subject.Id,
            Status = ReviewRunStatus.SkippedBudget,
            Stage = ReviewStage.Done,
            WaitingOn = ReviewWaitingOn.Bot,
            Round = 1,
            CostUsd = 0.25m,
            GitHubRepositoryKey = SkipFactory.Identity.Key,
            GitHubPrNumber = pr.Number,
            StartedAt = now,
            UpdatedAt = now,
            Iterations =
            [
                new ReviewIteration
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened",
                    HeadSha = pr.HeadSha, BaseSha = pr.BaseSha, StartedAt = now,
                },
            ],
            Nodes =
            [
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = ReviewIntake.NodeId, Kind = ReviewNodeKind.Code,
                    Iteration = 1, Sequence = 1, Status = ReviewNodeStatus.Succeeded, StartedAt = now, CompletedAt = now,
                },
            ],
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);
        return runId;
    }

    private static async Task<ReviewRunStatus> StatusAsync(SkipFactory factory, Guid id, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking()
            .Where(run => run.Id == id).Select(run => run.Status).SingleAsync(ct);
    }

    private static async Task<int> IterationCountAsync(SkipFactory factory, Guid id, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.AsNoTracking()
            .CountAsync(iteration => iteration.RunId == id, ct);
    }

    /// <summary>The real host with the executor off, so a wake stays on the signal for the assertion.</summary>
    private sealed class SkipFactory : AntiphonWebAppFactory
    {
        internal const string Repo = "acme/c2183-skip";
        internal static readonly CodeHostRepositoryIdentity Identity = new(new Uri("https://github.example/api/v3/"), 2183);
        internal ScriptedCodeHost Host { get; } = new() { RepositoryIdentity = _ => Identity };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options =>
            {
                options.Enabled = false;
                options.Repos = [new ReviewPollingRepo { Repo = Repo }];
            });
            services.PostConfigure<ReviewCodeHostSettings>(options =>
                options.Hosts["github"].BaseUrl = Identity.Issuer.AbsoluteUri);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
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
