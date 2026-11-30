using Antiphon.Server.Application.Review;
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
}
