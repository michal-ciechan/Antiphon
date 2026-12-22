using Antiphon.Server.Application.Review.Abf;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #367: one finding a reviewer wrote badly does not reject its whole answer in tolerant mode. A finding with no body takes
/// its title; a finding that still cannot be read is dropped (its check reads as unverified) and the rest are kept. Strict mode is
/// unchanged.
/// </summary>
[Category("Unit")]
public class AbfReviewFindingsRepairTests
{
    private const string NoBody = """
        @abf 1 review-findings/1.0
        === finding F1
        check: CHK-1
        severity: major
        confidence: 0.8
        file: src/A.cs
        anchor: var a = 1;
        title: The lease is taken after the write
        === finding F2
        check: CHK-2
        severity: minor
        confidence: 0.7
        file: src/B.cs
        anchor: var b = 2;
        title: A name
        body: The name hides the field.
        === checks
        CHK-1 finding F1
        CHK-2 finding F2
        === end
        """;

    [Test]
    public void A_finding_with_no_body_takes_its_title_and_the_answer_is_kept()
    {
        var parsed = AbfParser.ParseReviewFindings(NoBody, AbfMode.Tolerant, ["CHK-1", "CHK-2"]);

        parsed.HasErrors.ShouldBeFalse(string.Join(", ", parsed.Document.Diagnostics.Select(d => $"{d.Code} {d.Name}")));
        var findings = parsed.Value.ShouldNotBeNull().Findings;
        findings.Select(f => f.Id).ShouldBe(["F1", "F2"]);
        findings[0].Body.ShouldBe("The lease is taken after the write");
        findings[1].Body.ShouldBe("The name hides the field.");
        var repaired = parsed.Document.Diagnostics.Where(d => d.Code == AbfCodes.ValueRepaired).ShouldHaveSingleItem();
        (repaired.Severity, repaired.Name, repaired.Line).ShouldBe((AbfSeverity.Warning, "body", 8));
        parsed.Value.Checks.Select(c => c.Status).ShouldBe(["finding", "finding"]);
    }

    [Test]
    public void Strict_mode_still_rejects_a_finding_with_no_body()
    {
        var parsed = AbfParser.ParseReviewFindings(NoBody, AbfMode.Strict, ["CHK-1", "CHK-2"]);

        parsed.Document.Diagnostics.Where(d => d.Severity == AbfSeverity.Error && d.Code == AbfCodes.MissingRequired)
            .ShouldHaveSingleItem().Name.ShouldBe("body");
        parsed.Document.Diagnostics.ShouldNotContain(d => d.Code == AbfCodes.ValueRepaired || d.Code == AbfCodes.DroppedFinding);
    }

    [Test]
    public void A_finding_that_cannot_be_read_is_dropped_its_check_is_unverified_and_the_rest_are_kept()
    {
        const string text = """
            @abf 1 review-findings/1.0
            === finding F1
            check: CHK-1
            severity: catastrophic
            confidence: 0.8
            file: src/A.cs
            body: Something is wrong.
            === finding F2
            check: CHK-2
            severity: minor
            confidence: 0.7
            file: src/B.cs
            anchor: var b = 2;
            body: The name hides the field.
            === checks
            CHK-1 finding F1
            CHK-2 finding F2
            CHK-3 pass
            === end
            """;

        var parsed = AbfParser.ParseReviewFindings(text, AbfMode.Tolerant, ["CHK-1", "CHK-2", "CHK-3"]);

        parsed.HasErrors.ShouldBeFalse(string.Join(", ", parsed.Document.Diagnostics.Select(d => $"{d.Code} {d.Name} {d.Severity}")));
        var doc = parsed.Value.ShouldNotBeNull();
        doc.Findings.ShouldHaveSingleItem().Id.ShouldBe("F2");
        var dropped = parsed.Document.Diagnostics.Where(d => d.Code == AbfCodes.DroppedFinding).ShouldHaveSingleItem();
        (dropped.Severity, dropped.Name, dropped.Line).ShouldBe((AbfSeverity.Warning, "F1", 2));
        dropped.Message.ShouldNotBeNull().ShouldContain("bad-enum (severity)");
        dropped.Message.ShouldContain("missing-required (anchor)");
        parsed.Document.Diagnostics.Where(d => d.Code is AbfCodes.BadEnum or AbfCodes.MissingRequired)
            .ShouldAllBe(d => d.Severity == AbfSeverity.Warning, "the dropped finding's errors are warnings now");

        var checks = doc.Checks.ToDictionary(c => c.CheckId);
        checks["CHK-1"].Status.ShouldBe("unverified");
        checks["CHK-1"].Detail.ShouldNotBeNull().ShouldStartWith("its finding F1 could not be read: ");
        checks["CHK-1"].FindingIds.ShouldBeEmpty();
        checks["CHK-2"].Status.ShouldBe("finding");
        checks["CHK-3"].Status.ShouldBe("pass");
    }

    [Test]
    public void A_missing_checks_record_is_still_an_error_when_a_finding_is_dropped()
    {
        // Headerless, so the document-level missing-record error is on line 1, the dropped finding's own line.
        const string text = """
            === finding F1
            check: CHK-1
            severity: major
            confidence: 0.8
            file: src/A.cs
            === end
            """;

        var parsed = AbfParser.ParseReviewFindings(text, AbfMode.Tolerant, ["CHK-1"]);

        parsed.HasErrors.ShouldBeTrue();
        parsed.Document.Diagnostics.ShouldContain(d => d.Code == AbfCodes.MissingRecord && d.Severity == AbfSeverity.Error && d.Name == "checks");
        parsed.Document.Diagnostics.ShouldContain(d => d.Code == AbfCodes.DroppedFinding && d.Name == "F1");
    }
}
