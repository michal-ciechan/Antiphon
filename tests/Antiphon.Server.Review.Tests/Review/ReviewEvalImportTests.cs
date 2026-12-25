using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #94 item 5: a past run's labelled outcomes become an eval case that parses back and scores.</summary>
[Category("Unit")]
public class ReviewEvalImportTests
{
    [Test]
    public void Fixed_and_external_findings_must_be_found_dismissed_ones_must_not_post_and_the_file_parses_back()
    {
        var imported = ReviewEvals.FromRun(ReviewHost.GitHub, "acme/widgets", 7, "base", "head",
        [
            ("src/Lease.cs", 40, ReviewSeverity.Major, ReviewFindingStatus.Fixed, false),
            ("src/Sync.cs", 12, ReviewSeverity.Minor, ReviewFindingStatus.Open, true),
            ("src/Names.cs", 3, ReviewSeverity.Nit, ReviewFindingStatus.Dismissed, false),
            ("src/Other.cs", 9, ReviewSeverity.Major, ReviewFindingStatus.Disputed, false),
            ("src/Open.cs", 9, ReviewSeverity.Major, ReviewFindingStatus.Open, false),
        ]);

        imported.Expect.MustFind.Select(m => (m.File, m.MinSeverity, m.Lines[0], m.Lines[1]))
            .ShouldBe([("src/Lease.cs", "major", 35, 45), ("src/Sync.cs", "minor", 7, 17)]);
        imported.Expect.MustNotPost.ShouldHaveSingleItem().Lines.ShouldBe([2, 4]);
        (imported.BaseSha, imported.HeadSha).ShouldBe(("base", "head"), "GitHub #212: a PR case is pinned at the base and head the run reviewed");

        var parsed = ReviewEvals.Parse(ReviewEvals.Write(imported));
        (parsed.Repo, parsed.PrNumber, parsed.Expect.MustFind.Count, parsed.Expect.MustNotPost.Count).ShouldBe(("acme/widgets", (int?)7, 2, 1));
        parsed.Name = "imported";
        var run = new ReviewEvalRunState(Guid.NewGuid(), ReviewRunStatus.AwaitingFixes, [], [],
        [
            new ReviewEvalFinding("F1", "src/Lease.cs", 41, ReviewSeverity.Major, "Released early", "", true),
            new ReviewEvalFinding("F2", "src/Sync.cs", 12, ReviewSeverity.Minor, "No timeout", "", true),
        ], 0);
        ReviewEvals.Score(parsed, run).Passed.ShouldBeTrue();
    }
}
