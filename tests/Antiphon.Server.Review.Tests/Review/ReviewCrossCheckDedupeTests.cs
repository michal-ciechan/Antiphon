using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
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

    /// <summary>
    /// GitHub #224: two checks on one defect inside one method (one diff hunk, more than three lines apart) fold into the
    /// major finding. The same distance with titles that share few words stays two findings. -1 still turns the pass off.
    /// </summary>
    [Test]
    public void Same_hunk_beyond_the_three_line_window_merges_and_unrelated_titles_do_not()
    {
        const string hunk = "@@ -20,4 +20,18 @@ void ExecuteAsync(CancellationToken ct)\n+        while (await timer.WaitForNextTickAsync(ct))";
        const string majorTitle = "An exception outside the per-cache try ends the hosted monitor";
        const string minorTitle = "Per-cache cleanup outside the try ends the hosted monitor";
        var major = Candidate("SEED-0004", ReviewSeverity.Major, 0.9, 22, majorTitle, hunk: hunk);
        var minor = Candidate("SEED-0002", ReviewSeverity.Minor, 0.8, 29, minorTitle, hunk: hunk);

        var (kept, merged) = ReviewCrossCheckDedupe.Merge([minor, major], window: 3, minOverlap: 0.5);
        var one = kept.ShouldHaveSingleItem();
        one.Check.ShouldBe("SEED-0004");
        one.Severity.ShouldBe(ReviewSeverity.Major);
        one.AlsoChecks.ShouldBe(["SEED-0002"]);
        one.Body.ShouldEndWith("_Also raised by: SEED-0002._");
        merged.ShouldHaveSingleItem().Reason.ShouldContain("merged into SEED-0004");
        Math.Abs(major.Line - minor.Line).ShouldBeGreaterThan(3);

        ReviewCrossCheckDedupe.Merge([
            major with { Title = "Rename the local counter" },
            minor with { Title = "The lock is released before the flush completes" }], 3, 0.5)
            .Kept.Count.ShouldBe(2, "same hunk and the same distance, but the titles share few words");
        ReviewCrossCheckDedupe.Merge([major, minor], -1, 0.5, wideWindow: 80, highOverlap: 0.6)
            .Kept.Count.ShouldBe(2, "-1 turns the hunk rule off too");
    }

    /// <summary>GitHub #224: a high title overlap merges across a method-sized window even when the hunks differ.</summary>
    [Test]
    public void A_high_title_overlap_uses_the_wide_window_and_a_low_one_does_not()
    {
        const string title = "An exception outside the per-cache try ends the hosted monitor";
        var head = Candidate("SEED-0004", ReviewSeverity.Major, 0.9, 25, title, hunk: "@@ -20,8 +20,12 @@ void Run()\n+        while (true)");
        var tail = Candidate("SEED-0002", ReviewSeverity.Minor, 0.8, 52, title, hunk: "@@ -40,8 +48,12 @@ void Run()\n+            metrics.Clear(caches);");

        ReviewCrossCheckDedupe.Merge([head, tail], 3, 0.5).Kept.Count.ShouldBe(2, "different hunks and outside the 3-line window");
        var (kept, merged) = ReviewCrossCheckDedupe.Merge([head, tail], 3, 0.5, wideWindow: 80, highOverlap: 0.6);
        kept.ShouldHaveSingleItem().Severity.ShouldBe(ReviewSeverity.Major);
        merged.ShouldHaveSingleItem().Reason.ShouldContain("merged into SEED-0004");

        ReviewCrossCheckDedupe.Merge([
            head with { Title = "Rename the local counter" },
            tail with { Title = "The lock is released before the flush completes" }], 3, 0.5, wideWindow: 80, highOverlap: 0.6)
            .Kept.Count.ShouldBe(2, "the wide window still requires a high title overlap");
    }

    /// <summary>GitHub #224: a check-less finding and a checked one from another group merge under the same wide rule.</summary>
    [Test]
    public void A_check_less_finding_merges_with_a_checked_one_from_another_group()
    {
        const string title = "Pane state is never dropped so a reopened pane reuses stale outage state";
        var check = Candidate("SEED-0001", ReviewSeverity.Major, 0.9, 92, title, group: "correctness");
        var checkLess = Candidate("none", ReviewSeverity.Minor, 0.8, 114, "Pane state is never dropped so a reopened pane gets no log", group: "reliability");

        var (kept, merged) = ReviewCrossCheckDedupe.Merge([checkLess, check], 3, 0.5, wideWindow: 80, highOverlap: 0.6);
        var one = kept.ShouldHaveSingleItem();
        one.Check.ShouldBe("SEED-0001");
        one.Severity.ShouldBe(ReviewSeverity.Major);
        one.Body.ShouldEndWith("_Also raised by: reliability (no check)._");
        merged.ShouldHaveSingleItem().Reason.ShouldContain("merged into SEED-0001");
    }

    /// <summary>GitHub #224: a semantic answer folds a same-file pair the title rule left apart, keeping the higher severity.</summary>
    [Test]
    public void A_semantic_same_answer_folds_titles_that_share_few_words()
    {
        var minor = Candidate("SEED-0001", ReviewSeverity.Minor, 0.8, 22, "Rename the local counter", cid: "C1");
        var major = Candidate("SEED-0004", ReviewSeverity.Major, 0.9, 49, "A timer callback can observe a disposed cache", cid: "C2");
        const string answer = """
            @abf 1 decision-response/1.0
            === response cross-check-semantic
            === answer same_c1_c2
            value: 0.90
            confidence: 0.8
            reason: same defect
            === end
            """;

        var pairs = ReviewCrossCheckDedupe.UnmergedPairs([minor, major]);
        ReviewCrossCheckDedupe.ReadSamePairs(answer, pairs).ShouldBe([("C1", "C2")]);
        var (kept, merged) = ReviewCrossCheckDedupe.FoldSame([minor, major], [("C1", "C2")]);
        var one = kept.ShouldHaveSingleItem();
        one.Check.ShouldBe("SEED-0004");
        one.Severity.ShouldBe(ReviewSeverity.Major);
        one.AlsoChecks.ShouldBe(["SEED-0001"]);
        one.Body.ShouldEndWith("_Also raised by: SEED-0001._");
        merged.ShouldHaveSingleItem().Reason.ShouldContain("semantic similarity");
        ReviewCrossCheckDedupe.ReadSamePairs("@abf 1 decision-response/1.0\n=== response cross-check-semantic\n=== end\n", pairs)
            .ShouldBeEmpty();
    }

    /// <summary>GitHub #224: when the verifier names another candidate, that one is kept and takes the higher severity.</summary>
    [Test]
    public void A_verifier_duplicate_verdict_folds_into_the_named_candidate()
    {
        var minor = Candidate("SEED-0001", ReviewSeverity.Minor, 0.8, 92, "Pane state is never dropped", cid: "C1");
        var major = Candidate("SEED-0004", ReviewSeverity.Major, 0.9, 25, "A timer callback can observe a disposed cache", cid: "C2");
        var assessments = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal)
        {
            ["C1"] = new(0.9, 0.8, "The behaviour holds.", "Worth raising."),
            ["C2"] = new(0.85, 0.4, "Same facts as C1.", "The finding duplicates C1, and Major is overstated."),
        };

        ReviewCrossCheckDedupe.NamedDuplicate(assessments["C2"].WorthReason).ShouldBe("C1");
        ReviewCrossCheckDedupe.NamedDuplicate(assessments["C2"].FactsReason).ShouldBe("C1");
        var (kept, merged) = ReviewCrossCheckDedupe.FoldVerifierDuplicates([minor, major], assessments);
        var one = kept.ShouldHaveSingleItem();
        one.Cid.ShouldBe("C1");
        one.Check.ShouldBe("SEED-0001");
        one.Severity.ShouldBe(ReviewSeverity.Major, "the folded finding was major");
        one.AlsoChecks.ShouldBe(["SEED-0004"]);
        one.Body.ShouldEndWith("_Also raised by: SEED-0004._");
        merged.ShouldHaveSingleItem().Reason.ShouldBe(
            "merged into SEED-0001 at src/Sync.cs:92 (same file, 67 lines apart, verifier: duplicate of C2)");

        ReviewCrossCheckDedupe.FoldVerifierDuplicates([minor, major], new Dictionary<string, ReviewVerification>
        {
            ["C2"] = new(0.85, 0.4, "Different defect.", "Worth raising on its own."),
        }).Kept.Count.ShouldBe(2);
    }

    /// <summary>
    /// GitHub #332: the semantic pass asks about pairs in one file only, as its prompt says; a tie keeps the assigned check's finding over a
    /// check-less one (then the one in the diff), whichever came first; a verifier's duplicate in another file says so.
    /// </summary>
    [Test]
    public void C332_semantic_pairs_stay_in_one_file_and_a_tie_keeps_the_assigned_checks_finding()
    {
        var dedicated = Candidate("CONTRACTS-ACCOUNT-KEY", ReviewSeverity.Major, 0.85, 328, "Four consumers read the key as a numeric id",
            group: "contracts", cid: "C1") with { File = "Web/Controllers/SaveController.cs" };
        var general = Candidate("none", ReviewSeverity.Major, 0.85, 23, "The key accepts any value", group: "general", cid: "C2")
            with { File = "Expressions/Functions.cs" };
        ReviewCrossCheckDedupe.UnmergedPairs([general, dedicated]).ShouldBeEmpty("findings in different files are never paired");

        var sameFile = general with { File = dedicated.File, Line = 40 };
        ReviewCrossCheckDedupe.UnmergedPairs([sameFile, dedicated]).ShouldHaveSingleItem();
        var (kept, merged) = ReviewCrossCheckDedupe.FoldSame([sameFile, dedicated], [("C2", "C1")]);
        var one = kept.ShouldHaveSingleItem();
        (one.Cid, one.Check, one.File, one.Line).ShouldBe(("C1", "CONTRACTS-ACCOUNT-KEY", "Web/Controllers/SaveController.cs", 328));
        merged.ShouldHaveSingleItem().Reason.ShouldBe(
            "merged into CONTRACTS-ACCOUNT-KEY at Web/Controllers/SaveController.cs:328 (same file, 288 lines apart, semantic similarity)");

        // Two assigned checks tied: the one on a line in the diff is kept.
        var outside = Candidate("SEED-0001", ReviewSeverity.Major, 0.85, 10, "Lock released early", cid: "C3") with { InDiff = false };
        var inside = Candidate("SEED-0004", ReviewSeverity.Major, 0.85, 30, "Lock released early", cid: "C4");
        ReviewCrossCheckDedupe.FoldSame([outside, inside], [("C3", "C4")]).Kept.ShouldHaveSingleItem().Cid.ShouldBe("C4");
        // The rule pass breaks a tie the same way.
        ReviewCrossCheckDedupe.Merge([sameFile with { Line = 327, Title = dedicated.Title }, dedicated], 3, 0.5).Kept.ShouldHaveSingleItem()
            .Check.ShouldBe("CONTRACTS-ACCOUNT-KEY");

        // A verifier may name a duplicate in another file; the reason no longer says "same file".
        var assessments = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal)
        {
            ["C2"] = new(0.85, 0.4, "Same facts as C1.", "Duplicates C1."),
        };
        ReviewCrossCheckDedupe.FoldVerifierDuplicates([dedicated, general], assessments).Merged.ShouldHaveSingleItem().Reason.ShouldBe(
            "merged into CONTRACTS-ACCOUNT-KEY at Web/Controllers/SaveController.cs:328 (another file, Expressions/Functions.cs:23, verifier: duplicate of C2)");
    }

    private static FindingCandidate Candidate(string check, ReviewSeverity severity, double confidence, int line, string title, string[]? flags = null,
        string group = "group", string? hunk = null, string cid = "") =>
        new(cid, group, check, severity, confidence, "src/Sync.cs", line, null, true, $"anchor {line}", title, $"Body from {check}.", null,
            flags ?? [], hunk);

    [Test]
    public void C391_collate_takes_the_reviewer_outputs_in_the_plans_group_order_not_the_order_the_groups_finished()
    {
        static ReviewerOutput Out(string check) => new([new AbfFinding("F1", check, "minor", 1, "src/a.cs", "anchor", "Body.", "Title", [],
            new AbfLineRange(3, 3), null, 0)], [], null, []);
        ReviewGroup[] groups = [new("seed", ["SEED-0001"], false, "standard", 0), new("simplicity", ["SIMP-0001"], false, "standard", 0)];

        // Both reviewers hit the cache (the same answers); only the order they finished in differs between the run and its re-run.
        var run = ReviewReviewSteps.InPlanOrder([("simplicity", Out("SIMP-0001")), ("seed", Out("SEED-0001"))], groups);
        var rerun = ReviewReviewSteps.InPlanOrder([("seed", Out("SEED-0001")), ("simplicity", Out("SIMP-0001"))], groups);
        run.Select(o => o.Group).ShouldBe(["seed", "simplicity"]);
        ReviewWalk.ToJson(rerun.Select(o => o.Output).ToList()).ShouldBe(ReviewWalk.ToJson(run.Select(o => o.Output).ToList()),
            "collate's request, and so its cache key and the candidate numbers, are the same");

        // A group the plan does not name comes after, by key; two outputs of one group keep their order.
        ReviewReviewSteps.InPlanOrder([("zeta", Out("Z")), ("alpha", Out("A")), ("seed", Out("S2")), ("seed", Out("S3"))], groups)
            .Select(o => (o.Group, o.Output!.Findings[0].Check)).ShouldBe([("seed", "S2"), ("seed", "S3"), ("alpha", "A"), ("zeta", "Z")]);
    }
}
