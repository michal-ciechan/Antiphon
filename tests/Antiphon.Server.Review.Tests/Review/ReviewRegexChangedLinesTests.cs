using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #365: a <c>kind: regex</c> check's <c>lines</c> option matches the diff's added lines (the default), its removed lines,
/// or both, so a removed setting is caught as well as a new one.
/// </summary>
[Category("Unit")]
public class ReviewRegexChangedLinesTests
{
    private const string Flip =
        "diff --git a/config/kafka.yaml b/config/kafka.yaml\n" +
        "--- a/config/kafka.yaml\n" +
        "+++ b/config/kafka.yaml\n" +
        "@@ -3,3 +3,3 @@\n" +
        " consumer:\n" +
        "-  enableAutoCommit: false\n" +
        "+  enableAutoCommit: true\n" +
        "   group: orders\n";

    private const string TrailingRemoval =
        "diff --git a/config/kafka.yaml b/config/kafka.yaml\n" +
        "--- a/config/kafka.yaml\n" +
        "+++ b/config/kafka.yaml\n" +
        "@@ -1,3 +1,2 @@\n" +
        " a: 1\n" +
        " b: 2\n" +
        "-securityProtocol: SSL\n";

    private const string DeletedFile =
        "diff --git a/config/old.yaml b/config/old.yaml\n" +
        "deleted file mode 100644\n" +
        "--- a/config/old.yaml\n" +
        "+++ /dev/null\n" +
        "@@ -1 +0,0 @@\n" +
        "-securityProtocol: SSL\n";

    [Test]
    public void Removed_lines_are_matched_and_anchored_on_the_new_line_where_they_were()
    {
        var finding = ReviewRegexChecks.Evaluate(Flip, [Check(ReviewCheck.LinesRemoved, "enableAutoCommit: false")]).Findings.ShouldHaveSingleItem();

        finding.File.ShouldBe("config/kafka.yaml");
        finding.Line.ShouldBe(4);
        finding.Body.ShouldStartWith("1 removed lines match; anchored where the first was removed (base line 4)\nRemoved line: enableAutoCommit: false");
        ReviewRegexChecks.Evaluate(Flip, [Check(ReviewCheck.LinesRemoved, "enableAutoCommit: true")]).Findings.ShouldBeEmpty();
    }

    [Test]
    public void The_default_still_matches_added_lines_only()
    {
        ReviewRegexChecks.Evaluate(Flip, [Check(ReviewCheck.LinesAdded, "enableAutoCommit: false")]).Findings.ShouldBeEmpty();
        ReviewRegexChecks.Evaluate(Flip, [Check(ReviewCheck.LinesAdded, "enableAutoCommit")]).Findings.ShouldHaveSingleItem().Body
            .ShouldStartWith("1 added lines match; anchored to the first");
    }

    [Test]
    public void Both_matches_either_side_and_anchors_on_the_first_in_diff_order()
    {
        var finding = ReviewRegexChecks.Evaluate(Flip, [Check(ReviewCheck.LinesBoth, "enableAutoCommit")]).Findings.ShouldHaveSingleItem();

        finding.Line.ShouldBe(4);
        finding.Body.ShouldStartWith("2 changed lines match (1 added, 1 removed); anchored to the first, removed at base line 4");
    }

    [Test]
    public void A_removal_that_ends_its_hunk_is_anchored_on_the_hunk_s_last_line()
    {
        var line = ReviewRegexChecks.ChangedLines(TrailingRemoval).ShouldHaveSingleItem();

        line.ShouldBe(new ReviewRegexChecks.ChangedLine("config/kafka.yaml", 2, "securityProtocol: SSL", true, 3));
        ReviewRegexChecks.Evaluate(TrailingRemoval, [Check(ReviewCheck.LinesRemoved, "securityProtocol")]).Findings.ShouldHaveSingleItem().Line.ShouldBe(2);
    }

    [Test]
    public void A_deleted_file_has_no_new_line_to_anchor_on()
    {
        ReviewRegexChecks.ChangedLines(DeletedFile).ShouldBeEmpty();
        ReviewRegexChecks.Evaluate(DeletedFile, [Check(ReviewCheck.LinesRemoved, "securityProtocol")]).Findings.ShouldBeEmpty();
    }

    [Test]
    public void Changed_lines_keep_diff_order_and_both_line_numbers()
    {
        ReviewRegexChecks.ChangedLines(Flip).ShouldBe(
        [
            new ReviewRegexChecks.ChangedLine("config/kafka.yaml", 4, "  enableAutoCommit: false", true, 4),
            new ReviewRegexChecks.ChangedLine("config/kafka.yaml", 4, "  enableAutoCommit: true", false, 0),
        ]);
        ReviewRegexChecks.AddedLines(Flip).ShouldBe([new ReviewRegexChecks.AddedLine("config/kafka.yaml", 4, "  enableAutoCommit: true")]);
    }

    [Test]
    public void The_parser_reads_lines_on_a_regex_check_only()
    {
        var removed = ReviewCheckParser.Parse(File("lines: removed"), "checks/kafka-semantic.md");
        removed.Errors.ShouldBeEmpty();
        removed.Check!.Lines.ShouldBe(ReviewCheck.LinesRemoved);
        ReviewCheckParser.Parse(File("lines: BOTH"), "checks/kafka-semantic.md").Check!.Lines.ShouldBe(ReviewCheck.LinesBoth);

        var absent = ReviewCheckParser.Parse(File(""), "checks/kafka-semantic.md").Check!;
        absent.Lines.ShouldBe(ReviewCheck.LinesAdded);
        ReviewCheckParser.Parse(File("lines: added"), "checks/kafka-semantic.md").Check!.PromptHash.ShouldBe(absent.PromptHash);
        removed.Check.PromptHash.ShouldNotBe(absent.PromptHash);

        ReviewCheckParser.Parse(File("lines: sideways"), "checks/kafka-semantic.md").Errors
            .ShouldBe(["checks/kafka-semantic.md: 'lines' must be added, removed or both, not 'sideways'."]);
        const string model = "---\nid: m\ntitle: A model check\nseverity: minor\nlines: removed\n---\n# @model: Selector\nAsk.\n";
        ReviewCheckParser.Parse(model, "checks/m.md").Errors.ShouldBe(["checks/m.md: 'lines' is only valid when kind is regex."]);
    }

    private static string File(string linesLine) =>
        "---\nid: kafka-semantic\ntitle: Kafka semantic setting changed\nseverity: nit\nkind: regex\npattern: 'enableAutoCommit'\n"
        + (linesLine.Length > 0 ? linesLine + "\n" : "") + "---\n# @humans: Why\nA person decides semantic Kafka settings.\n";

    private static ReviewCheck Check(string lines, string pattern) =>
        new("kafka-semantic", "Kafka semantic setting changed", "general", ReviewSeverity.Nit, [], "active", false,
            ReviewCheckTriggers.None, [], [], "hash", "memory")
        {
            Kind = ReviewCheck.RegexKind,
            Pattern = pattern,
            Lines = lines,
        };
}
