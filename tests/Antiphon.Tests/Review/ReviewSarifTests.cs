using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #80: SARIF diagnostics on changed lines become findings.</summary>
[Category("Unit")]
public class ReviewSarifTests
{
    public const string Sarif = """
        { "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "Microsoft.CodeAnalysis" } }, "results": [
          { "ruleId": "CA2016", "level": "warning", "message": { "text": "Forward the CancellationToken parameter to methods. More text." },
            "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///C:/build/src/Lease.cs" }, "region": { "startLine": 13 } } } ] },
          { "ruleId": "CA1869", "level": "note", "message": { "text": "Cache and reuse JsonSerializerOptions" },
            "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "src/Lease.cs" }, "region": { "startLine": 40 } } } ] } ] } ] }
        """;

    private const string Diff = "diff --git a/src/Lease.cs b/src/Lease.cs\n--- a/src/Lease.cs\n+++ b/src/Lease.cs\n@@ -10,2 +12,2 @@\n-a\n+        try { }\n+        finally { _lock.Release(); }\n";

    [Test]
    public void Diagnostics_on_changed_lines_become_findings_and_the_rest_are_counted()
    {
        var diagnostics = ReviewSarif.Parse(Sarif);
        diagnostics.Count.ShouldBe(2);
        ReviewSarif.ChangedPath("file:///C:/build/src/Lease.cs", ["src/Lease.cs", "Lease.cs"]).ShouldBe("src/Lease.cs");

        var (findings, offDiff, overCap) = ReviewSarif.ToFindings(diagnostics, Diff, new ReviewSarifSettings());

        var one = findings.ShouldHaveSingleItem();
        (one.Check, one.Severity, one.File, one.Lines!.Value.Start, one.Anchor).ShouldBe(("CA2016", "minor", "src/Lease.cs", 13, "finally { _lock.Release(); }"));
        one.Title.ShouldBe("CA2016: Forward the CancellationToken parameter to methods");
        offDiff.ShouldBe(1);
        overCap.ShouldBe(0);
        ReviewSarif.ToFindings(diagnostics, Diff, new ReviewSarifSettings { MaxFindings = 0 }).OverCap.ShouldBe(1);
        ReviewSarif.PackSection(findings).ShouldContain("- src/Lease.cs:13 CA2016:");
    }
}
