using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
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
        window.Cut.ShouldBe(["package-lock.json"]);
        window.Partial.ShouldBe(["src/Lease.cs", "tests/App.Tests/LeaseTests.cs"], "each gets an equal first share");
        window.Describe().ShouldBe("0 of 3 files in full, 2 cut short, 1 left out (package-lock.json)");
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
    public void A_diff_inside_the_budget_is_whole_and_paths_rank_as_expected()
    {
        var diff = Section("src/A.cs", 100);
        var window = ReviewDiffWindow.Build(diff, 24_000);
        window.Complete.ShouldBeTrue();
        window.Text.TrimEnd().ShouldBe(diff.TrimEnd());
        window.Describe().ShouldBe("the whole diff (1 files)");

        ReviewDiffWindow.Rank("src/Lease.cs").ShouldBe(0);
        ReviewDiffWindow.Rank("client/src/app.test.tsx").ShouldBe(1);
        ReviewDiffWindow.Rank("tests/Antiphon.Tests/X.cs").ShouldBe(1);
        ReviewDiffWindow.Rank("src/Foo.Tests/Bar.cs").ShouldBe(1);
        ReviewDiffWindow.Rank("docs/readme.md").ShouldBe(1);
        ReviewDiffWindow.Rank("server/Migrations/20261130_Init.Designer.cs").ShouldBe(2);
        ReviewDiffWindow.Rank("client/package-lock.json").ShouldBe(2);
        ReviewDiffWindow.Rank("pkg/thing_test.go").ShouldBe(1);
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
