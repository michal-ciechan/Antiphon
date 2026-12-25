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
        ReviewProxyAnchor.Header("deploy/config.yaml", 31, root, "abc123", "it is a blank line in the same file").ShouldBe(
            "ℹ️ This finding is about `deploy/config.yaml:31` ([view](https://github.com/acme/widgets/blob/abc123/deploy/config.yaml#L31)), "
            + "which is outside the diff; it is posted here because it is a blank line in the same file.\n\n");
        ReviewProxyAnchor.BlobRoot(null).ShouldBeNull();
    }

    /// <summary>GitHub #93: the header's reason says what kind of line a rule picked and where, or gives the model's own reason.</summary>
    [Test]
    public void The_header_reason_names_the_rule_or_carries_the_models_reason()
    {
        ReviewProxyAnchor.Reason(new ReviewProxyHost("a.cs", 3, "same file, blank line"))
            .ShouldBe("it is a blank line in the same file, unlikely to be read as the subject");
        ReviewProxyAnchor.Reason(new ReviewProxyHost("a.cs", 3, "same folder, closing bracket"))
            .ShouldBe("it is a closing bracket in a file in the same folder, unlikely to be read as the subject");
        ReviewProxyAnchor.Reason(new ReviewProxyHost("a.cs", 3, "another changed file, first line in the diff"))
            .ShouldBe("it is the file's first line in the diff in another changed file, unlikely to be read as the subject");
        ReviewProxyAnchor.Reason(new ReviewProxyHost("a.cs", 3, "model, probability 0.8", ReviewProxyAnchor.ModelPicker, 0.8,
            "This is the call site of\nLeaseStore.Release.")).ShouldBe("this is the call site of LeaseStore.Release");
        ReviewProxyAnchor.Reason(new ReviewProxyHost("a.cs", 3, "model, probability 0.8", ReviewProxyAnchor.ModelPicker, 0.8, " "))
            .ShouldBe("the review model judged it the line most related to the finding");
    }

    /// <summary>
    /// GitHub #93: the model is offered the finding's own file first, then (any-file) the same folder and any changed file, never a
    /// taken line, with one id per line across the publish.
    /// </summary>
    [Test]
    public void Model_candidates_follow_the_rules_file_order_skip_taken_lines_and_share_ids()
    {
        var right = ReviewProxyAnchor.RightSideLines(Diff);
        var ids = new Dictionary<(string Path, int Line), string>();
        var taken = new HashSet<(string, int)> { ("deploy/values.yaml", 11) };

        var sameFile = ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "same-file", taken, ids);
        sameFile.Select(c => $"{c.Id} {c.Path}:{c.Line}").ShouldBe(["l1 deploy/values.yaml:10", "l2 deploy/values.yaml:12", "l3 deploy/values.yaml:13"]);
        var anyFile = ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "any-file", taken, ids);
        // The same line keeps its id.
        string.Join(",", anyFile.Select(c => c.Id)).ShouldBe("l1,l2,l3,l4,l5");
        anyFile[3].Path.ShouldBe("deploy/other.yaml");
        ReviewProxyModelPicker.Candidates(right, "src/Untouched.cs", "same-file", taken, ids).ShouldBeEmpty();
        ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "off", taken, ids).ShouldBeEmpty();
    }

    /// <summary>
    /// GitHub #93: a pick is used only for one of that finding's candidates, not refused, and at or above the probability floor, the
    /// option's probability held to the stated confidence.
    /// </summary>
    [Test]
    public void Model_answers_are_read_against_each_findings_candidates_and_the_probability_floor()
    {
        var right = ReviewProxyAnchor.RightSideLines(Diff);
        var ids = new Dictionary<(string Path, int Line), string>();
        var none = new HashSet<(string, int)>();
        IReadOnlyList<(ReviewProxyAsk, IReadOnlyList<ReviewProxyCandidate>)> asks =
        [
            (new ReviewProxyAsk("F-1", "Major", "Tag never read", "deploy/values.yaml", 40, "The tag is not read."),
                ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "same-file", none, ids)),
            (new ReviewProxyAsk("F-2", "Minor", "Other", "deploy/other.yaml", 9, "Body"),
                ReviewProxyModelPicker.Candidates(right, "deploy/other.yaml", "same-file", none, ids)),
            (new ReviewProxyAsk("F-3", "Minor", "Third", "deploy/values.yaml", 50, "Body"),
                ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "same-file", none, ids)),
            (new ReviewProxyAsk("F-4", "Minor", "Fourth", "deploy/values.yaml", 60, "Body"),
                ReviewProxyModelPicker.Candidates(right, "deploy/values.yaml", "same-file", none, ids)),
        ];
        var text = """
            @abf 1 decision-response/1.0
            === response proxy-line-pick
            === answer host_f1
            value: l2
            confidence: 0.9
            reason: The tag line feeds the out-of-diff read.
            l2 0.8
            l1 0.2
            === answer host_f2
            value: l1
            confidence: 0.9
            reason: Not this finding's file.
            l1 1
            === answer host_f3
            value: l3
            confidence: 0.4
            reason: Unsure.
            l3 0.9
            l1 0.1
            === answer host_f4
            refused: true
            reason: No related line.
            === end
            """;

        var picks = ReviewProxyModelPicker.Read(text, asks);

        picks.Keys.ShouldBe([0], "f2 named another file's line, f3 is below the floor once held to its confidence, f4 refused");
        var (line, probability, reason) = picks[0];
        (line.Path, line.Line, probability, reason).ShouldBe(("deploy/values.yaml", 11, 0.8, "The tag line feeds the out-of-diff read."));
        ReviewProxyModelPicker.Read("not abf", asks).ShouldBeEmpty();
        ReviewProxyModelPicker.Read(null, asks).ShouldBeEmpty();
        var input = ReviewProxyModelPicker.Input(asks);
        input.ShouldContain("host_f1: F-1 [Major] Tag never read\nAbout deploy/values.yaml:40 (outside the diff)");
        input.ShouldContain("l2 deploy/values.yaml:11 |   tag: 1.0.1");
        ReviewProxyModelPicker.Instructions(asks).ShouldContain("host_f1 (F-1), host_f2 (F-2), host_f3 (F-3), host_f4 (F-4)");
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

    /// <summary>A later push whose diff shows the constructor as a context line (line 6) after an added field.</summary>
    private const string LaterDiff =
        "diff --git a/src/Lease.cs b/src/Lease.cs\n--- a/src/Lease.cs\n+++ b/src/Lease.cs\n@@ -3,4 +3,5 @@ namespace Leasing;\n"
        + " public sealed class Lease\n {\n+    private readonly object _gate = new();\n     public Lease(IDbContext db)\n     {\n";

    /// <summary>GitHub #93: the proxy host is stored on the finding as camelCase JSON and reads back the same.</summary>
    [Test]
    public void Host_anchor_json_round_trips_path_line_and_rule()
    {
        var picked = new ReviewHostAnchor("src/Lease.cs", 15, "model, probability 0.8", Picker: "model", Probability: 0.8);
        ReviewProxyAnchor.Write(picked).ShouldBe(
            """{"path":"src/Lease.cs","line":15,"rule":"model, probability 0.8","picker":"model","probability":0.8}""");
        ReviewProxyAnchor.Read(ReviewProxyAnchor.Write(picked)).ShouldBe(picked);

        var host = new ReviewHostAnchor("src/Lease.cs", 15, "same file, closing bracket");

        var json = ReviewProxyAnchor.Write(host).ShouldNotBeNull();

        json.ShouldBe("""{"path":"src/Lease.cs","line":15,"rule":"same file, closing bracket"}""", "null noted fields are omitted");
        ReviewProxyAnchor.Read(json).ShouldBe(host);
        var noted = host with { NotedHeadSha = "cccccccccccccccccccccccccccccccccccccccc", NotedLine = 6 };
        ReviewProxyAnchor.Write(noted)!.ShouldContain("\"notedHeadSha\":\"cccccccccccccccccccccccccccccccccccccccc\",\"notedLine\":6");
        ReviewProxyAnchor.Read(ReviewProxyAnchor.Write(noted)).ShouldBe(noted);
        ReviewProxyAnchor.Read(null).ShouldBeNull();
        ReviewProxyAnchor.Read("").ShouldBeNull();
        ReviewProxyAnchor.Read("{not json").ShouldBeNull("an unreadable host is no host, not a failed sync");
        ReviewProxyAnchor.Read("[]").ShouldBeNull();
        ReviewProxyAnchor.Read("{}").ShouldBeNull("a host with no path or line is no host");
    }

    /// <summary>GitHub #93: the real anchor on a right-side context line of a later diff is the line the note names.</summary>
    [Test]
    public void A_right_side_anchor_is_the_real_line_now_in_the_diff()
    {
        ReviewProxyAnchor.RealLine(LaterDiff, "src/Lease.cs", "public Lease(IDbContext db)").ShouldBe(6);
        ReviewProxyAnchor.RealLine(LaterDiff, "src/Lease.cs", "private readonly object _gate = new();").ShouldBe(5, "an added line counts too");

        var note = ReviewProxyAnchor.Note(new ReviewHostAnchor("src/Lease.cs", 15, "same file, closing bracket"), 6, "src/Lease.cs",
            "https://github.com/acme/widgets", "cccccccccccccccccccccccccccccccccccccccc").ShouldNotBeNull();
        note.ShouldBe("ℹ️ The line this thread is about, `src/Lease.cs:6`, is now in this PR's diff "
            + "([view](https://github.com/acme/widgets/blob/cccccccccccccccccccccccccccccccccccccccc/src/Lease.cs#L6)). "
            + "The conversation stays on this thread. This host line is still not the subject.");
        ReviewProxyAnchor.Note(new ReviewHostAnchor("src/Lease.cs", 15, "same file, closing bracket"), 6, "src/Lease.cs", null, "ccc")
            .ShouldBe("ℹ️ The line this thread is about, `src/Lease.cs:6`, is now in this PR's diff. "
                + "The conversation stays on this thread. This host line is still not the subject.", "no link without a blob root, as the header");
    }

    /// <summary>Width check: a diff that does not show the anchor on its right side has no real line.</summary>
    [Test]
    public void A_diff_that_misses_the_anchor_does_not_count_as_the_real_line()
    {
        ReviewProxyAnchor.RealLine(LaterDiff, "src/Lease.cs", "public void Dispose()").ShouldBeNull();
        ReviewProxyAnchor.RealLine(LaterDiff, "src/Other.cs", "public Lease(IDbContext db)").ShouldBeNull("another file's section");
        ReviewProxyAnchor.RealLine(Diff, "deploy/values.yaml", "tag: 1.0.0").ShouldBeNull("a removed line is not on the right side");
        ReviewProxyAnchor.RealLine(LaterDiff, "src/Lease.cs", "   ").ShouldBeNull();
        ReviewProxyAnchor.RealLine(null, "src/Lease.cs", "public Lease(IDbContext db)").ShouldBeNull();
    }

    /// <summary>Width check: one note per finding, and none without a real line.</summary>
    [Test]
    public void A_noted_host_is_not_noted_again()
    {
        var noted = new ReviewHostAnchor("src/Lease.cs", 15, "same file, closing bracket", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 6);
        ReviewProxyAnchor.Note(noted, 6, "src/Lease.cs", "https://github.com/acme/widgets", "cccccccccccccccccccccccccccccccccccccccc")
            .ShouldBeNull("a later head does not note it again");
        ReviewProxyAnchor.Note(noted with { NotedHeadSha = null, NotedLine = null }, null, "src/Lease.cs", "https://github.com/acme/widgets", "ccc")
            .ShouldBeNull("the real line is not in the diff");
    }
}
