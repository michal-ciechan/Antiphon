using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #77: a diff cut by file priority, not from the top, with what was cut named.</summary>
[Category("Unit")]
public class ReviewDiffWindowTests
{
    private static string Section(string path, int bodyChars) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n+{new string('x', bodyChars)}\n";

    [Test]
    public void Production_code_comes_before_tests_and_lockfiles_whatever_the_path_order()
    {
        var diff = Section("package-lock.json", 3_000) + Section("tests/App.Tests/LeaseTests.cs", 3_000) + Section("src/Lease.cs", 3_000);
        var window = ReviewDiffWindow.Build(diff, 3_000);

        window.Text.IndexOf("+++ b/src/Lease.cs", StringComparison.Ordinal).ShouldBe(window.Text.IndexOf("+++ b/", StringComparison.Ordinal),
            "the production file is first, though git sorted it last");
        window.Text.ShouldContain("+++ b/tests/App.Tests/LeaseTests.cs");
        window.Text.ShouldNotContain("+++ b/package-lock.json", Case.Sensitive);
        window.Text.ShouldEndWith("... (1 generated file changed, +1 -0 lines; summarised, not shown)\n");
        window.Cut.ShouldBeEmpty();
        window.Summarised.ShouldBe(["package-lock.json"], "GitHub #138: a lockfile is generated, shown as a count only");
        window.Partial.ShouldBe(["src/Lease.cs", "tests/App.Tests/LeaseTests.cs"], "each gets an equal first share");
        window.Describe().ShouldBe("0 of 3 files in full, 2 cut short, 1 summarised");
        window.DescribeByClass().ShouldBe("0 of 1 production file in full, 1 cut short; 0 of 1 test file in full, 1 cut short; "
            + "1 generated file summarised");
    }

    [Test]
    public void One_large_file_cannot_fill_the_window()
    {
        var diff = Section("src/Huge.cs", 100_000) + Section("src/Small.cs", 500) + Section("src/Other.cs", 500);
        var window = ReviewDiffWindow.Build(diff, 24_000);

        window.Text.ShouldContain("+++ b/src/Small.cs");
        window.Text.ShouldContain("+++ b/src/Other.cs");
        window.Partial.ShouldBe(["src/Huge.cs"]);
        window.Cut.ShouldBeEmpty();
        window.Text.Length.ShouldBeLessThan(24_200);
        window.Text.ShouldContain("more characters of src/Huge.cs not shown");
    }

    [Test]
    public void A_diff_inside_the_budget_is_whole_and_summarises_nothing()
    {
        var diff = Section("src/A.cs", 100);
        var window = ReviewDiffWindow.Build(diff, 24_000);
        window.Complete.ShouldBeTrue();
        window.Text.TrimEnd().ShouldBe(diff.TrimEnd());
        window.Describe().ShouldBe("the whole diff (1 files)");

        var withSnapshot = Section("tests/A.verified.txt", 100) + diff;
        var whole = ReviewDiffWindow.Build(withSnapshot, 24_000);
        whole.Complete.ShouldBeTrue("a snapshot is summarised only when the diff does not fit");
        whole.Summarised.ShouldBeEmpty();
        whole.Text.ShouldContain("+++ b/tests/A.verified.txt");
        whole.Text.IndexOf("+++ b/src/A.cs", StringComparison.Ordinal)
            .ShouldBeLessThan(whole.Text.IndexOf("+++ b/tests/A.verified.txt", StringComparison.Ordinal), "production still comes first");
        whole.DescribeByClass().ShouldBe("the whole diff (2 files)");
    }

    private static string SectionLines(string path, int lines, int charsPerLine) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1,{lines} @@\n"
        + string.Concat(Enumerable.Range(0, lines).Select(_ => "+" + new string('y', charsPerLine) + "\n"));

    /// <summary>
    /// GitHub #138, as seen: a 222-file PR where 218 files are approval-test snapshots that git sorts ahead of the 3 production
    /// files. The old window saw only snapshots; now the production files are seen in full and the snapshots are a count.
    /// </summary>
    [Test]
    public void Snapshots_sorted_first_by_path_are_summarised_and_the_production_files_are_seen_in_full()
    {
        var snapshots = string.Concat(Enumerable.Range(1, 218).Select(i => Section($"IntegrationTests/Approvals/Case{i:000}.verified.txt", 1_000)));
        var diff = snapshots + Section("src/Lease.cs", 2_000) + Section("src/LeaseStore.cs", 2_000) + Section("src/Renewal.cs", 2_000)
            + Section("tests/Unit/LeaseTests.cs", 1_000);
        diff.Length.ShouldBeGreaterThan(24_000);

        var window = ReviewDiffWindow.Build(diff, 24_000);

        foreach (var path in new[] { "src/Lease.cs", "src/LeaseStore.cs", "src/Renewal.cs", "tests/Unit/LeaseTests.cs" })
            window.Text.ShouldContain("+++ b/" + path);
        window.Text.ShouldNotContain(".verified.txt", Case.Sensitive, "no snapshot is shown");
        window.Text.ShouldContain("... (218 snapshot/fixture files changed, +218 -0 lines; summarised, not shown)");
        window.Partial.ShouldBeEmpty();
        window.Cut.ShouldBeEmpty();
        window.Summarised.Count.ShouldBe(218);
        window.Files.ShouldBe(222);
        window.Complete.ShouldBeFalse();
        window.Describe().ShouldBe("4 of 222 files in full, 218 summarised");
        window.DescribeByClass().ShouldBe("all 3 production files; the 1 test file; 218 snapshot/fixture files summarised");
        window.Classes.Select(c => c.Class).ShouldBe([ReviewFileClass.Production, ReviewFileClass.Test, ReviewFileClass.Snapshot]);
    }

    [Test]
    public void Snapshots_are_shown_last_when_summarising_is_configured_off_or_nothing_else_changed()
    {
        var snapshots = string.Concat(Enumerable.Range(1, 30).Select(i => Section($"IntegrationTests/Approvals/Case{i:000}.verified.txt", 1_000)));
        var diff = snapshots + Section("src/Lease.cs", 1_000);
        var shown = new ReviewFileClassifier(new ReviewFileSettings { Classes = { ["Snapshot"] = new() { Summarise = false } } });

        var off = ReviewDiffWindow.Build(diff, 24_000, shown);
        off.Summarised.ShouldBeEmpty();
        off.Text.IndexOf("+++ b/src/Lease.cs", StringComparison.Ordinal).ShouldBe(off.Text.IndexOf("+++ b/", StringComparison.Ordinal));
        off.Text.ShouldContain("+++ b/src/Lease.cs\n@@ -1 +1 @@\n+" + new string('x', 1_000));
        off.Cut.ShouldNotBeEmpty();
        off.DescribeByClass().ShouldStartWith($"the 1 production file; {30 - off.Partial.Count - off.Cut.Count} of 30 snapshot/fixture files in full, ");

        var notSummarised = ReviewDiffWindow.Build(diff, 24_000, summarise: false);
        notSummarised.Summarised.ShouldBeEmpty();
        notSummarised.Cut.ShouldBe(off.Cut);

        var onlySnapshots = ReviewDiffWindow.Build(snapshots, 24_000);
        onlySnapshots.Summarised.ShouldBeEmpty("with nothing else changed, the snapshots are the change");
        onlySnapshots.Text.ShouldContain("+++ b/IntegrationTests/Approvals/Case001.verified.txt");
        onlySnapshots.Cut.ShouldNotBeEmpty();
    }

    [Test]
    public void Within_a_class_larger_changes_come_first_not_path_order()
    {
        var diff = SectionLines("src/A.cs", 1, 2_000) + SectionLines("src/B.cs", 5, 400) + SectionLines("src/C.cs", 3, 600);
        var window = ReviewDiffWindow.Build(diff, 3_000);

        window.Partial.ShouldBe(["src/B.cs", "src/C.cs"], "five changed lines, then three");
        window.Cut.ShouldBe(["src/A.cs"], "one changed line, though git sorted it first");
        window.Text.IndexOf("+++ b/src/B.cs", StringComparison.Ordinal).ShouldBe(window.Text.IndexOf("+++ b/", StringComparison.Ordinal));
        window.DescribeByClass().ShouldBe("0 of 3 production files in full, 2 cut short, 1 left out; left out: src/A.cs");
        ReviewDiffWindow.ChangedLines(SectionLines("src/B.cs", 5, 4) + "-gone\n").ShouldBe((5, 1), "header lines are not changes");
    }

    [Test]
    public void The_categorise_state_names_the_classes_it_saw()
    {
        var snapshots = string.Concat(Enumerable.Range(1, 218).Select(i => Section($"IntegrationTests/Approvals/Case{i:000}.verified.txt", 1_000)));
        var diff = snapshots + Section("src/Lease.cs", 2_000) + Section("src/LeaseStore.cs", 2_000) + Section("src/Renewal.cs", 2_000);
        var window = ReviewDiffWindow.Build(diff, 24_000);

        var state = ReviewCategorisation.BuildState("Renew leases", null, "full", [], window, null);

        state.ShouldContain("Diff (all 3 production files; 218 snapshot/fixture files summarised; production code first, then tests, "
            + "then config and docs, then snapshots, fixtures and generated files):");
        ("\nSaw " + window.DescribeByClass()).ShouldBe("\nSaw all 3 production files; 218 snapshot/fixture files summarised",
            "the categorise and select node summaries append this line");
    }

    private static FindingCandidate Finding(string file, string anchor) =>
        new("C1", "group", "SEED-0001", ReviewSeverity.Major, 0.9, file, 1, null, true, anchor, "Title", "Body", null, [], null);

    /// <summary>
    /// The verifier sees the findings' own files, not the first characters of the whole diff: here the production file comes after
    /// 25,000 characters of tests and after twenty other production files that would fill a whole-diff window. The old
    /// <c>diff[..24000]</c> cut (or a whole-diff <see cref="ReviewDiffWindow.Build"/>) leaves the finding's file out.
    /// </summary>
    [Test]
    public void The_verifier_window_holds_the_findings_file_placed_after_24000_characters_of_tests()
    {
        const string anchor = "finally { _lock.Release(); }";
        var others = string.Concat(Enumerable.Range(1, 20).Select(i => Section($"src/Other{i:00}.cs", 1_400)));
        var lease = "diff --git a/zsrc/Lease.cs b/zsrc/Lease.cs\n--- a/zsrc/Lease.cs\n+++ b/zsrc/Lease.cs\n@@ -10,2 +10,3 @@\n     {\n+        " + anchor + "\n     }\n";
        var diff = Section("app/tests/App.Tests/BigTests.cs", 25_000) + others + lease;
        diff.IndexOf("+++ b/zsrc/Lease.cs", StringComparison.Ordinal).ShouldBeGreaterThan(24_000);

        var context = ReviewReviewSteps.VerifyContext([Finding("zsrc/Lease.cs", anchor)], diff, 24_000);

        context.Text.ShouldContain("+++ b/zsrc/Lease.cs");
        context.Text.ShouldContain("+        " + anchor);
        context.Text.ShouldNotContain("BigTests.cs", Case.Sensitive, "only the findings' files");
        context.Describe().ShouldBe("the whole diff (1 files)");
        ReviewDiffWindow.Build(diff, 24_000).Cut.ShouldContain("zsrc/Lease.cs", "a whole-diff window would leave it out");
    }

    [Test]
    public void With_no_findings_file_in_the_diff_the_verifier_gets_the_whole_diff_window()
    {
        var diff = Section("src/A.cs", 100) + Section("tests/ATests.cs", 100);
        var context = ReviewReviewSteps.VerifyContext([Finding("src/NotInTheDiff.cs", "x")], diff, 24_000);
        context.Files.ShouldBe(2);
        context.Text.ShouldContain("+++ b/src/A.cs");
        context.Text.ShouldContain("+++ b/tests/ATests.cs");
        ReviewReviewSteps.VerifyContext([Finding("src/A.cs", "x")], "", 24_000).Describe().ShouldBe("no diff");
    }

    [Test]
    public void A_budget_of_zero_or_less_is_one_character()
    {
        var diff = Section("src/A.cs", 100) + Section("src/B.cs", 100);
        foreach (var budget in new[] { 0, -5 })
        {
            var window = ReviewDiffWindow.Build(diff, budget);
            window.Partial.ShouldBe(["src/A.cs"], $"budget {budget}");
            window.Cut.ShouldBe(["src/B.cs"]);
            window.Text.ShouldStartWith("d\n... (");
        }
    }

    [Test]
    public void A_diff_with_no_file_header_is_one_section_named_diff()
    {
        ReviewDiffWindow.Build("@@ -1 +1 @@\n+hello world\n", 5).ShouldSatisfyAllConditions(
            w => w.Text.ShouldBe("@@ -1"),
            w => w.Files.ShouldBe(1),
            w => w.Partial.ShouldBe(["(diff)"]),
            w => w.Describe().ShouldBe("0 of 1 files in full, 1 cut short"));
        ReviewDiffWindow.Build("+hello\n", 100).Complete.ShouldBeTrue();
    }

    [Test]
    public void More_files_than_budget_over_the_minimum_share_cuts_the_rest_and_names_eight()
    {
        var diff = string.Concat(Enumerable.Range(1, 10).Select(i => Section($"src/F{i:00}.cs", 1_000)));
        var three = ReviewDiffWindow.Build(diff, 3_000);
        three.Files.ShouldBe(10);
        three.Partial.ShouldBe(["src/F03.cs"], "each file gets at least 1,500 characters, so the budget runs out on the third");
        three.Cut.Count.ShouldBe(7);
        three.Describe().ShouldStartWith("2 of 10 files in full, 1 cut short, 7 left out (src/F04.cs, ");

        var one = ReviewDiffWindow.Build(diff, 1_000);
        one.Cut.Count.ShouldBe(9);
        one.Describe().ShouldBe("0 of 10 files in full, 1 cut short, 9 left out (src/F02.cs, src/F03.cs, src/F04.cs, src/F05.cs, src/F06.cs, "
            + "src/F07.cs, src/F08.cs, src/F09.cs, ...)");
    }
}
