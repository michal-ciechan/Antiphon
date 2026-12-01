using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #93: a finding outside the diff gets a thread on an innocent diff line, with a note saying so.</summary>
[Category("Unit")]
public class ReviewProxyAnchorTests
{
    private const string Diff = """
        diff --git a/deploy/values.yaml b/deploy/values.yaml
        --- a/deploy/values.yaml
        +++ b/deploy/values.yaml
        @@ -10,4 +10,5 @@ app:
           name: web
        -  tag: 1.0.0
        +  tag: 1.0.1
        +
           # resources follow
        diff --git a/deploy/other.yaml b/deploy/other.yaml
        --- a/deploy/other.yaml
        +++ b/deploy/other.yaml
        @@ -1,2 +1,2 @@
        -x: 1
        +x: 2
         y: 3

        """;

    [Test]
    public void Right_side_lines_carry_new_file_numbers()
    {
        var lines = ReviewProxyAnchor.RightSideLines(Diff);
        lines["deploy/values.yaml"].Select(l => l.Line).ShouldBe([10, 11, 12, 13]);
        lines["deploy/values.yaml"][1].Text.ShouldBe("  tag: 1.0.1");
    }

    [Test]
    public void A_blank_line_in_the_same_file_wins_then_a_comment_and_taken_lines_are_skipped()
    {
        var none = new HashSet<(string, int)>();
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.SameFile, none)
            .ShouldBe(new ReviewProxyHost("deploy/values.yaml", 12, "same file, blank line"));
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.SameFile, new HashSet<(string, int)> { ("deploy/values.yaml", 12) })
            .ShouldBe(new ReviewProxyHost("deploy/values.yaml", 13, "same file, comment line"));
    }

    [Test]
    public void Another_file_hosts_only_with_any_file_and_off_hosts_nothing()
    {
        var none = new HashSet<(string, int)>();
        ReviewProxyAnchor.Pick(Diff, "deploy/config.yaml", ReviewProxyAnchor.SameFile, none).ShouldBeNull("the file is not in the diff");
        var host = ReviewProxyAnchor.Pick(Diff, "deploy/config.yaml", ReviewProxyAnchor.AnyFile, none).ShouldNotBeNull();
        host.Path.ShouldBe("deploy/values.yaml");
        host.Rule.ShouldStartWith("same folder, ");
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.Off, none).ShouldBeNull();
    }

    [Test]
    public void The_header_names_the_real_location_with_a_permalink_at_the_reviewed_head()
    {
        var root = ReviewProxyAnchor.BlobRoot("https://github.com/acme/widgets/pull/7");
        root.ShouldBe("https://github.com/acme/widgets");
        ReviewProxyAnchor.Header("deploy/config.yaml", 31, root, "abc123").ShouldStartWith(
            "ℹ️ This thread is about `deploy/config.yaml:31` ([view](https://github.com/acme/widgets/blob/abc123/deploy/config.yaml#L31)), outside this PR's diff.");
        ReviewProxyAnchor.BlobRoot(null).ShouldBeNull();
    }

    /// <summary>A blank context line whose leading space a diff source stripped still counts, as in <see cref="ReviewDiffAnchors"/>.</summary>
    [Test]
    public void Right_side_lines_count_an_empty_line_inside_a_hunk()
    {
        const string diff = "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1,3 +1,4 @@\n one\n\n+three\n four\n";
        ReviewProxyAnchor.RightSideLines(diff)["src/A.cs"].ShouldBe([(1, "one"), (2, ""), (3, "three"), (4, "four")]);
        ReviewDiffAnchors.Locate(diff, "src/A.cs", "four")!.Line.ShouldBe(4, "the anchor resolver numbers it the same way");
        ReviewProxyAnchor.RightSideLines(diff + "\n")["src/A.cs"].Count.ShouldBe(4, "an empty row after the hunk is not a line");
        ReviewProxyAnchor.Pick(diff, "src/A.cs", ReviewProxyAnchor.SameFile, new HashSet<(string, int)>())
            .ShouldBe(new ReviewProxyHost("src/A.cs", 2, "same file, blank line"));
    }

    [Test]
    public void Any_file_falls_back_to_another_changed_file_outside_the_folder()
    {
        ReviewProxyAnchor.Pick(Diff, "lib/config.yaml", ReviewProxyAnchor.AnyFile, new HashSet<(string, int)>())
            .ShouldBe(new ReviewProxyHost("deploy/values.yaml", 12, "another changed file, blank line"));
    }

    [Test]
    public void With_every_line_taken_there_is_no_host()
    {
        var values = new HashSet<(string, int)> { ("deploy/values.yaml", 10), ("deploy/values.yaml", 11), ("deploy/values.yaml", 12), ("deploy/values.yaml", 13) };
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.SameFile, values).ShouldBeNull();
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.AnyFile, values)!.Path.ShouldBe("deploy/other.yaml");
        var all = new HashSet<(string, int)>(values) { ("deploy/other.yaml", 1), ("deploy/other.yaml", 2) };
        ReviewProxyAnchor.Pick(Diff, "deploy/values.yaml", ReviewProxyAnchor.AnyFile, all).ShouldBeNull();
    }

    [Test]
    public void A_closing_bracket_comes_before_the_first_line_then_any_line()
    {
        const string diff = "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1,2 +1,3 @@\n int a = 1;\n+int b = 2;\n });\n";
        var taken = new HashSet<(string, int)>();
        ReviewProxyAnchor.Pick(diff, "src/A.cs", ReviewProxyAnchor.SameFile, taken).ShouldBe(new ReviewProxyHost("src/A.cs", 3, "same file, closing bracket"));
        taken.Add(("src/A.cs", 3));
        ReviewProxyAnchor.Pick(diff, "src/A.cs", ReviewProxyAnchor.SameFile, taken).ShouldBe(new ReviewProxyHost("src/A.cs", 1, "same file, first line in the diff"));
        taken.Add(("src/A.cs", 1));
        ReviewProxyAnchor.Pick(diff, "src/A.cs", ReviewProxyAnchor.SameFile, taken).ShouldBe(new ReviewProxyHost("src/A.cs", 2, "same file, a line of the diff"));
    }
}
