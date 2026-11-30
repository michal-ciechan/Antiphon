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
}
