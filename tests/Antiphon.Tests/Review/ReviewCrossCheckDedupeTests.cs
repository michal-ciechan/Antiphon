using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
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

    [Test]
    public void Exactly_the_window_apart_merges_one_more_does_not()
    {
        const string title = "One failed external call aborts the whole loop";
        var a = Candidate("A", ReviewSeverity.Major, 0.9, 10, title);
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Minor, 0.9, 13, title)], 3, 0.5).Kept.Count.ShouldBe(1, "3 lines apart");
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Minor, 0.9, 14, title)], 3, 0.5).Kept.Count.ShouldBe(2, "4 lines apart");
        ReviewCrossCheckDedupe.Merge([a, Candidate("B", ReviewSeverity.Minor, 0.9, 7, title)], 3, 0.5).Kept.Count.ShouldBe(1, "3 lines above");
    }

    [Test]
    public void A_title_overlap_of_exactly_the_minimum_merges_and_just_under_does_not()
    {
        ReviewCrossCheckDedupe.Overlap("alpha beta", "alpha gamma delta epsilon").ShouldBe(0.5);
        ReviewCrossCheckDedupe.Merge([Candidate("A", ReviewSeverity.Major, 0.9, 10, "alpha beta"),
            Candidate("B", ReviewSeverity.Minor, 0.9, 11, "alpha gamma delta epsilon")], 3, 0.5).Kept.Count.ShouldBe(1);
        ReviewCrossCheckDedupe.Overlap("alpha beta gamma", "alpha delta epsilon").ShouldBeLessThan(0.5);
        ReviewCrossCheckDedupe.Merge([Candidate("A", ReviewSeverity.Major, 0.9, 10, "alpha beta gamma"),
            Candidate("B", ReviewSeverity.Minor, 0.9, 11, "alpha delta epsilon")], 3, 0.5).Kept.Count.ShouldBe(2);
        ReviewCrossCheckDedupe.Overlap("The a of", "the an").ShouldBe(0, "stop words only");
    }

    [Test]
    public void Three_checks_fold_into_the_strongest_naming_both_others()
    {
        const string title = "One failed external call aborts the whole loop";
        var (kept, merged) = ReviewCrossCheckDedupe.Merge([
            Candidate("A", ReviewSeverity.Major, 0.9, 41, title),
            Candidate("C", ReviewSeverity.Blocker, 0.6, 42, title),
            Candidate("B", ReviewSeverity.Minor, 0.95, 40, title)], 3, 0.5);
        var one = kept.ShouldHaveSingleItem();
        one.Check.ShouldBe("C");
        one.Body.ShouldEndWith("_Also raised by: A, B._");
        merged.Select(m => (m.Folded.Check, m.Into.Check)).ShouldBe([("A", "C"), ("B", "C")]);
    }

    [Test]
    public void At_equal_severity_the_more_confident_finding_is_kept()
    {
        const string title = "One failed external call aborts the whole loop";
        var (kept, _) = ReviewCrossCheckDedupe.Merge([
            Candidate("A", ReviewSeverity.Major, 0.7, 40, title),
            Candidate("B", ReviewSeverity.Major, 0.9, 41, title)], 3, 0.5);
        kept.ShouldHaveSingleItem().Check.ShouldBe("B");
    }

    [Test]
    public void Kept_candidates_stay_in_collate_order_whatever_their_severity()
    {
        const string title = "One failed external call aborts the whole loop";
        var (kept, merged) = ReviewCrossCheckDedupe.Merge([
            Candidate("X", ReviewSeverity.Minor, 0.9, 1, "Lock released early"),
            Candidate("Y", ReviewSeverity.Major, 0.9, 50, title),
            Candidate("Y2", ReviewSeverity.Blocker, 0.9, 51, title),
            Candidate("Z", ReviewSeverity.Nit, 0.9, 100, "Rename the variable")], 3, 0.5);
        kept.Select(k => k.Check).ShouldBe(["X", "Y2", "Z"]);
        merged.ShouldHaveSingleItem().Folded.Check.ShouldBe("Y");
    }

    [Test]
    public void A_merged_candidate_names_the_folded_checks_and_an_open_finding_of_another_check_is_a_twin()
    {
        const string title = "One failed external call aborts the whole loop";
        var (kept, _) = ReviewCrossCheckDedupe.Merge([Candidate("A", ReviewSeverity.Major, 0.9, 40, title), Candidate("B", ReviewSeverity.Minor, 0.9, 41, title)], 3, 0.5);
        kept.ShouldHaveSingleItem().AlsoChecks.ShouldBe(["B"]);

        var open = new ReviewFinding { Key = "F1", FilePath = "src/Sync.cs", LineStart = 42, CheckId = "A", Title = title };
        ReviewCrossCheckDedupe.OpenTwin(Candidate("B", ReviewSeverity.Minor, 0.9, 40, title), [open], 3, 0.5).ShouldBeSameAs(open);
        ReviewCrossCheckDedupe.OpenTwin(Candidate("A", ReviewSeverity.Minor, 0.9, 40, title), [open], 3, 0.5).ShouldBeNull("same check: collate's exact-anchor rule");
        ReviewCrossCheckDedupe.OpenTwin(Candidate("B", ReviewSeverity.Minor, 0.9, 46, title), [open], 3, 0.5).ShouldBeNull("4 lines apart");
        ReviewCrossCheckDedupe.OpenTwin(Candidate("B", ReviewSeverity.Minor, 0.9, 41, "Rename the variable"), [open], 3, 0.5).ShouldBeNull("another defect");
        ReviewCrossCheckDedupe.OpenTwin(Candidate("B", ReviewSeverity.Minor, 0.9, 41, title), [open], -1, 0.5).ShouldBeNull("-1 turns it off");
    }

    /// <summary>
    /// CARD-2203: a finding raised outside the assigned checks carries check <c>none</c>, so the reviewer group is its source.
    /// Two such findings from different groups, a line apart with similar titles, are one defect; the kept body names the
    /// other group. From one group (that reviewer chose to raise two), too far apart or about another defect they stay apart.
    /// </summary>
    [Test]
    public void Two_check_less_findings_from_different_reviewer_groups_merge_but_not_from_one_group_or_far_apart()
    {
        const string title = "The doc comment names the wrong default";
        var dataLoss = Candidate("none", ReviewSeverity.Minor, 0.8, 105, title, group: "data-loss");
        var mixed = Candidate("none", ReviewSeverity.Minor, 0.7, 107, "Doc comment names the wrong default value", group: "concurrency+errors");

        var (kept, merged) = ReviewCrossCheckDedupe.Merge([dataLoss, mixed], window: 3, minOverlap: 0.5);
        var one = kept.ShouldHaveSingleItem();
        one.Group.ShouldBe("data-loss", "the more confident one is kept");
        one.Body.ShouldEndWith("_Also raised by: concurrency+errors (no check)._");
        merged.ShouldHaveSingleItem().Reason.ShouldBe(
            "merged into data-loss (no check) at src/Sync.cs:105 (same file, 2 lines apart, similar title)");

        ReviewCrossCheckDedupe.Merge([dataLoss, mixed with { Group = "data-loss" }], 3, 0.5)
            .Kept.Count.ShouldBe(2, "one reviewer group raised two: collate's own rule applies");
        ReviewCrossCheckDedupe.Merge([dataLoss, mixed with { Line = 111, Anchor = "anchor 111" }], 3, 0.5)
            .Kept.Count.ShouldBe(2, "different anchors 6 lines apart");
        ReviewCrossCheckDedupe.Merge([dataLoss, mixed with { Title = "Lock is released before the save" }], 3, 0.5)
            .Kept.Count.ShouldBe(2, "different defects");
    }

    private static FindingCandidate Candidate(string check, ReviewSeverity severity, double confidence, int line, string title, string[]? flags = null,
        string group = "group") =>
        new("", group, check, severity, confidence, "src/Sync.cs", line, null, true, $"anchor {line}", title, $"Body from {check}.", null,
            flags ?? [], null);
}
