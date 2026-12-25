using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #206: (1) a run that could not post (a dry run, or a Local commit pair whose host takes no reviews) scores "posted" from
/// publish's placement decision for mustFind, mustNotPost, maxPosted and noise, and says which basis it used; (2) an eval is scored
/// against each case as it started (its snapshot), says when a case changed since, and re-scores against the current file on request.
/// </summary>
[Category("Unit")]
public sealed class ReviewEvalCaseSnapshotTests
{
    private const string LocalCase = """
        host: Local
        repo: acme/widgets
        baseSha: aaaaaaaa
        headSha: bbbbbbbb
        expect:
          mustFind:
            - file: src/Lease.cs
              phrases: [released before the save]
              minSeverity: major
          mustNotPost:
            - file: src/Lease.cs
              phrases: [naming]
          maxPosted: 1
        """;

    private static ReviewEvalFinding Finding(string key, string title, ReviewSeverity severity, string? placement) =>
        new(key, "src/Lease.cs", 12, severity, title, "", Posted: false) { Placement = placement, PlacedBy = "facts" };

    private static ReviewEvalRunState Run(bool couldNotPost, params ReviewEvalFinding[] findings) =>
        new(Guid.NewGuid(), ReviewRunStatus.Closed, [], [], findings, 0.1m) { PostedFromPlacement = couldNotPost };

    [Test]
    public void A_run_that_could_not_post_scores_posted_from_placement_for_every_posting_expectation()
    {
        var c = ReviewEvals.Parse(LocalCase);
        var inline = Finding("F1", "Lock released before the save", ReviewSeverity.Major, ReviewPlacementNames.Inline);

        // Before GitHub #206 (what was posted): the must-find fails as "not posted", and noise is 0.
        var byPosted = ReviewEvals.Score(c, Run(couldNotPost: false, inline));
        byPosted.PostedBasis.ShouldBe(ReviewEvalPostedBasis.Posted);
        byPosted.Checks.Single(k => k.Expectation.StartsWith("must find", StringComparison.Ordinal)).Detail.ShouldEndWith("(not posted)");

        // On placement: inline would post, so the must-find passes.
        var placed = ReviewEvals.Score(c, Run(couldNotPost: true, inline));
        placed.PostedBasis.ShouldBe(ReviewEvalPostedBasis.Placement);
        placed.Passed.ShouldBeTrue(string.Join("; ", placed.Checks.Where(k => !k.Passed).Select(k => $"{k.Expectation}: {k.Detail}")));
        placed.Recall.ShouldBe(1.0);
        placed.Noise.ShouldBe(0);

        // A known false positive placed in the summary would post: the must-not-post fails, maxPosted counts it, and it is noise.
        var naming = Finding("F2", "Odd naming", ReviewSeverity.Minor, ReviewPlacementNames.Summary);
        var noisy = ReviewEvals.Score(c, Run(couldNotPost: true, inline, naming));
        var mustNotPost = noisy.Checks.Single(k => k.Expectation.StartsWith("must not post", StringComparison.Ordinal));
        mustNotPost.Passed.ShouldBeFalse();
        mustNotPost.Detail.ShouldBe("F2 placed summary at src/Lease.cs:12");
        noisy.Checks.Single(k => k.Expectation == "at most 1 posted").Detail.ShouldBe("2 posted (by placement)");
        noisy.Noise.ShouldBe(1);

        // Left below the bar it would not post: the must-not-post holds and it is not noise; a below-bar must-find says where it went.
        var quiet = ReviewEvals.Score(c, Run(couldNotPost: true, inline, naming with { Placement = ReviewPlacementNames.BelowBar }));
        quiet.Passed.ShouldBeTrue();
        quiet.Noise.ShouldBe(0);
        ReviewEvals.Score(c, Run(couldNotPost: true, inline with { Placement = ReviewPlacementNames.BelowBar })).Checks
            .Single(k => k.Expectation.StartsWith("must find", StringComparison.Ordinal)).Detail.ShouldEndWith("(not posted: below-bar)");

        // A run whose findings recorded no placement (before GitHub #155) keeps scoring what was posted.
        ReviewEvals.Score(c, Run(couldNotPost: true, inline with { Placement = null })).PostedBasis.ShouldBe(ReviewEvalPostedBasis.Posted);
    }

    [Test]
    public void A_dry_run_or_a_Local_run_could_not_post_and_a_live_GitHub_run_could()
    {
        ReviewRun RunOf(ReviewHost host, bool dryRun) => new() { Id = Guid.NewGuid(), DryRun = dryRun, Subject = new ReviewSubject { Host = host } };
        ReviewEvalArtifactReplay.Project(RunOf(ReviewHost.Local, dryRun: false), [], [], [], 0m, 0m).PostedFromPlacement.ShouldBeTrue();
        ReviewEvalArtifactReplay.Project(RunOf(ReviewHost.GitHub, dryRun: true), [], [], [], 0m, 0m).PostedFromPlacement.ShouldBeTrue();
        ReviewEvalArtifactReplay.Project(RunOf(ReviewHost.GitHub, dryRun: false), [], [], [], 0m, 0m).PostedFromPlacement.ShouldBeFalse();
    }

    [Test]
    public void Cases_score_against_their_snapshot_say_when_the_file_changed_and_re_score_against_the_current_file_on_request()
    {
        var root = Directory.CreateTempSubdirectory("evals-206-");
        try
        {
            var suite = root.CreateSubdirectory("golden");
            var original = LocalCase.ReplaceLineEndings("\r\n");
            File.WriteAllText(Path.Combine(suite.FullName, "lease.yaml"), original);
            File.WriteAllText(Path.Combine(suite.FullName, "steady.yaml"), LocalCase);
            var loaded = ReviewEvals.Load(root.FullName, "golden");
            var lease = loaded.Single(c => c.Name == "lease");
            lease.SourceText.ShouldBe(original);
            lease.SourceHash.ShouldBe(ReviewEvals.CaseHash(LocalCase), "line endings do not change the hash");
            var snapshots = loaded.ToDictionary(c => c.Name, c => new ReviewEvalCaseSnapshot(c.SourceHash!, c.SourceText!));

            // The phrase is corrected after the eval ran, a case is added, and nothing else changes.
            File.WriteAllText(Path.Combine(suite.FullName, "lease.yaml"), LocalCase.Replace("released before the save", "released early"));
            File.WriteAllText(Path.Combine(suite.FullName, "added.yaml"), LocalCase);
            var current = ReviewEvals.Load(root.FullName, "golden");

            var kept = ReviewEvals.CasesToScore(current, snapshots, ["lease", "steady"], useCurrent: false);
            kept.Select(c => (c.Case.Name, c.Source, c.Changed)).ShouldBe([
                ("lease", ReviewEvalCaseSources.Snapshot, (bool?)true), ("steady", ReviewEvalCaseSources.Snapshot, (bool?)false),
            ], "a case added later is not part of the eval");
            kept[0].Case.Expect.MustFind.Single().Phrases.ShouldBe(["released before the save"], "scored against what was asked then");

            // GitHub #207: the re-score covers the cases the eval ran (a case added since, or one a start did not select, is not part of it).
            var now = ReviewEvals.CasesToScore(current, snapshots, ["lease", "steady"], useCurrent: true);
            now.Select(c => (c.Case.Name, c.Source, c.Changed)).ShouldBe([
                ("lease", ReviewEvalCaseSources.Current, (bool?)true), ("steady", ReviewEvalCaseSources.Current, (bool?)false),
            ]);
            now.Single(c => c.Case.Name == "lease").Case.Expect.MustFind.Single().Phrases.ShouldBe(["released early"]);

            // An eval from before GitHub #206 kept no snapshot: it scores the current suite (a case without a run is missing), as before.
            ReviewEvals.CasesToScore(current, new Dictionary<string, ReviewEvalCaseSnapshot>(), ["lease"], useCurrent: false)
                .Select(c => (c.Case.Name, c.Source, c.Changed)).ShouldBe([
                    ("added", ReviewEvalCaseSources.Current, (bool?)null), ("lease", ReviewEvalCaseSources.Current, (bool?)null),
                    ("steady", ReviewEvalCaseSources.Current, (bool?)null),
                ]);

            // A removed case still scores from its snapshot, as changed; with the suite unreadable the snapshots still score.
            File.Delete(Path.Combine(suite.FullName, "steady.yaml"));
            ReviewEvals.CasesToScore(ReviewEvals.Load(root.FullName, "golden"), snapshots, ["lease", "steady"], useCurrent: false)
                .Single(c => c.Case.Name == "steady").Changed.ShouldBe(true);
            ReviewEvals.CasesToScore(null, snapshots, ["lease", "steady"], useCurrent: false).ShouldAllBe(c => c.Changed == null);
            Should.Throw<InvalidOperationException>(() => ReviewEvals.CasesToScore(null, snapshots, ["lease"], useCurrent: true));

            // The issue's case: the snapshot fails the run (recall 0) and keeps failing after the phrase was corrected.
            var run = Run(couldNotPost: true, Finding("F1", "Lock released early", ReviewSeverity.Major, ReviewPlacementNames.Inline));
            var scored = ReviewEvals.Labelled(ReviewEvals.Score(kept[0].Case, run), kept[0]);
            (scored.Passed, scored.Recall, scored.Expectations, scored.CaseChanged, scored.CaseHash)
                .ShouldBe((false, (double?)0.0, ReviewEvalCaseSources.Snapshot, (bool?)true, ReviewEvals.CaseHash(LocalCase)));
            ReviewEvals.Summarise("e1", "golden", [scored]).CasesChanged.ShouldBe(1);
            ReviewEvals.Labelled(ReviewEvals.Score(now.Single(c => c.Case.Name == "lease").Case, run), now[0]).Passed.ShouldBeTrue();

            ReviewEvalCaseSources.UseCurrent(null).ShouldBeFalse();
            ReviewEvalCaseSources.UseCurrent(" Current ").ShouldBeTrue();
            Should.Throw<ArgumentException>(() => ReviewEvalCaseSources.UseCurrent("latest"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task An_import_is_graded_against_the_suite_as_imported_until_asked_for_the_current_files()
    {
        var root = Directory.CreateTempSubdirectory("evals-206-");
        try
        {
            var suite = root.CreateSubdirectory("golden");
            File.WriteAllText(Path.Combine(suite.FullName, "lease.yaml"), LocalCase);
            var evals = new FakeEvalStore();
            var settings = Options.Create(new ReviewSettings { EvalSuitesPath = root.FullName });
            var service = new ReviewEvalService(null!, null!, null!, new("tester", null, []), new ReviewReadScope(null!, settings, null!), null!, settings,
                evalStore: evals);
            var state = Run(couldNotPost: true, Finding("F1", "Lock released early", ReviewSeverity.Major, ReviewPlacementNames.Inline));

            var imported = await service.ImportBundleAsync(new ReviewEvalImportBundleRequest(
                new ReviewEvalArtifactBundle(1, "remote", "golden", [new("lease", state)]), "engine-9"), default);
            imported.Score.Failed.ShouldBe(1, "the finding misses the phrase");
            evals.Imports.ShouldHaveSingleItem().CaseSnapshotsJson.ShouldNotBeNull().ShouldContain("released before the save");

            File.WriteAllText(Path.Combine(suite.FullName, "lease.yaml"), LocalCase.Replace("released before the save", "released early"));
            var asRan = await service.ScoreAsync(imported.EvalId, null, default);
            (asRan.Passed, asRan.Failed, asRan.Expectations, asRan.CasesChanged).ShouldBe((0, 1, ReviewEvalCaseSources.Snapshot, 1));
            var only = asRan.Cases.ShouldHaveSingleItem();
            (only.CaseChanged, only.PostedBasis).ShouldBe(((bool?)true, ReviewEvalPostedBasis.Placement));

            var rescored = await service.ScoreAsync(imported.EvalId, null, ReviewEvalCaseSources.Current, default);
            (rescored.Passed, rescored.Failed, rescored.Expectations, rescored.CasesChanged).ShouldBe((1, 0, ReviewEvalCaseSources.Current, 1));
            await Should.ThrowAsync<ValidationException>(() => service.ScoreAsync(imported.EvalId, null, "latest", default));

            (await service.ListAsync(null, null, null, default)).ShouldHaveSingleItem().CasesChanged.ShouldBe(1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class FakeEvalStore : IReviewEvalStore
    {
        public List<ReviewEvalImport> Imports { get; } = [];

        public Task AddImportAsync(ReviewEvalImport import, CancellationToken ct)
        {
            Imports.Add(import);
            return Task.CompletedTask;
        }

        public Task<ReviewEvalImport?> FindImportAsync(string evalId, CancellationToken ct) =>
            Task.FromResult(Imports.FirstOrDefault(i => i.EvalId == evalId));

        public Task<IReadOnlyList<ReviewEvalImport>> RecentImportsAsync(string? suite, string? variant, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewEvalImport>>(Imports.ToList());

        public Task<IReadOnlyList<ReviewEvalRunRow>> RecentEvalRunsAsync(string? suite, string? variant, int evals, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewEvalRunRow>>([]);

        public Task<IReadOnlyList<ReviewEvalRunRow>> EvalRunsAsync(string evalId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReviewEvalRunRow>>([]);

        public Task<IReadOnlyList<ReviewEvalVariant>> ListVariantsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewEvalVariant?> FindVariantAsync(string nameOrId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewEvalVariant> SaveVariantAsync(string name, string? description, string definitionJson, string actor, DateTime now,
            int? expectedRevision, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> DeleteVariantAsync(string name, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReviewEvalCaseHistory>> LatestCaseRunsAsync(string suite, IReadOnlyCollection<string> cases, string? variant,
            string epoch, int schemaVersion, DateTime now, CancellationToken ct) => throw new NotSupportedException();
    }
}
