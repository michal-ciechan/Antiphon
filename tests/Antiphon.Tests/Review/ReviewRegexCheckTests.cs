using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2280: one <c>kind: regex</c> check over the raw added lines of a diff.</summary>
[Category("Unit")]
public class ReviewRegexCheckTests
{
    // An ordinary string, so \r is a CR. A raw string would keep the backslash.
    private const string CrDiff =
        "diff --git a/src/values.yaml b/src/values.yaml\n" +
        "--- a/src/values.yaml\n" +
        "+++ b/src/values.yaml\n" +
        "@@ -1,2 +1,3 @@\n" +
        " line: one\n" +
        "+image: tag\r\n" +
        "+ok: true\n";

    [Test]
    public void cr_at_end_of_an_added_line_is_one_finding_on_that_line()
    {
        var check = new ReviewCheck(
            "no-cr",
            "No CR on added lines",
            "general",
            ReviewSeverity.Minor,
            [],
            "active",
            false,
            ReviewCheckTriggers.None,
            [],
            [],
            "hash",
            "memory")
        {
            Kind = ReviewCheck.RegexKind,
            Pattern = "\\r$",
        };

        var output = ReviewRegexChecks.Evaluate(CrDiff, [check]);

        var finding = output.Findings.ShouldHaveSingleItem();
        finding.File.ShouldBe("src/values.yaml");
        finding.Line.ShouldBe(2);
        finding.Check.ShouldBe("no-cr");
        finding.Severity.ShouldBe("minor");
        finding.Confidence.ShouldBe(1);
    }
}
