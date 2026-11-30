using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #89: the same defect found by two checks is posted once.</summary>
[Category("Unit")]
public class ReviewCrossCheckDedupeTests
{
    [Test]
    public void Two_checks_a_few_lines_apart_with_similar_titles_merge_into_the_stronger_one()
    {
        var logic = Candidate("SEED-0001", ReviewSeverity.Minor, 0.8, 40, "One failed external call aborts the whole loop", ["perf"]);
        var reliability = Candidate("INST-RELIABILITY", ReviewSeverity.Major, 0.9, 42, "A failed external call aborts the loop", ["security"]);

        var (kept, merged) = ReviewCrossCheckDedupe.Merge([logic, reliability], window: 3, minOverlap: 0.5);

        var one = kept.ShouldHaveSingleItem();
        one.Check.ShouldBe("INST-RELIABILITY");
        one.Severity.ShouldBe(ReviewSeverity.Major);
        one.Flags.ShouldBe(["security", "perf"], ignoreOrder: true);
        one.Body.ShouldEndWith("_Also raised by: SEED-0001._");
        merged.ShouldHaveSingleItem().Reason.ShouldBe("merged into INST-RELIABILITY at src/Sync.cs:42 (same file, 2 lines apart, similar title)");
    }

    [Test]
    public void Far_apart_different_titles_the_same_check_or_off_never_merge()
    {
        var a = Candidate("A", ReviewSeverity.Major, 0.9, 10, "One failed external call aborts the whole loop");
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Major, 0.9, 20, "One failed external call aborts the whole loop")], 3, 0.5)
            .Kept.Count.ShouldBe(2, "20 is outside the 3-line window");
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Major, 0.9, 11, "Lock is released before the save")], 3, 0.5)
            .Kept.Count.ShouldBe(2, "different defects");
        ReviewCrossCheckDedupe.Merge([a, Candidate("A", ReviewSeverity.Major, 0.9, 11, "One failed call aborts the loop")], 3, 0.5)
            .Kept.Count.ShouldBe(2, "same check: collate's own rule applies");
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Major, 0.9, 10, "One failed external call aborts the whole loop")], -1, 0.5)
            .Kept.Count.ShouldBe(2, "-1 turns the pass off");
    }

    private static FindingCandidate Candidate(string check, ReviewSeverity severity, double confidence, int line, string title, string[]? flags = null) =>
        new("", "group", check, severity, confidence, "src/Sync.cs", line, null, true, $"anchor {line}", title, $"Body from {check}.", null,
            flags ?? [], null);
}
