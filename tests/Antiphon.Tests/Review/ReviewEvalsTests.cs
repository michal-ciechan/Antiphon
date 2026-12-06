using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task Ceiling_budget_distinguishes_exact_spend_from_capped_spend_in_live_and_replay(bool saturated)
    {
        const decimal ceiling = 999_999_999_999.999999m;
        var run = new ReviewRun { Id = Guid.NewGuid(), Status = ReviewRunStatus.AtGate, CostUsd = ceiling };
        run.Nodes.Add(new ReviewNodeExecution
        {
            Warnings = saturated ? ["Review run cost reached the storage limit; the total was capped."] : null,
        });
        var budget = new ReviewEvalCase { Expect = new() { MaxCostUsd = ceiling } };
        var state = ReviewEvalArtifactReplay.Project(run, [], [], [], 0m);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var artifacts = new FileReviewArtifactStore(Options.Create(new ReviewArtifactSettings { Path = root.FullName }),
                TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
            var location = new ReviewArtifactLocation(run.Id, Guid.NewGuid(), 1, DateTime.UtcNow);
            var ct = CancellationToken.None;
            await ReviewEvalArtifactReplay.SaveAsync(artifacts, location, state, exclude: false, ct);
            var restored = (await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude: false, ct)).ShouldNotBeNull();

            var live = ReviewEvals.Score(budget, state);
            var replay = ReviewEvals.Score(budget, restored);
            (live.CostUsd, replay.CostUsd).ShouldBe((ceiling, ceiling));
            (live.Passed, replay.Passed).ShouldBe((!saturated, !saturated), "live and retained scores must agree about overflow");
        }
        finally
        {
            root.Delete(recursive: true);
        }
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
}
