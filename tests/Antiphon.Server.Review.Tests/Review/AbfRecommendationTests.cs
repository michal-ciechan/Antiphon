using Antiphon.Server.Application.Review.Abf;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #72: review-findings/1.0 takes an optional recommendation on a finding.</summary>
[Category("Unit")]
public class AbfRecommendationTests
{
    [Test]
    public void A_finding_recommendation_is_parsed_and_is_optional()
    {
        const string text = """
            @abf 1 review-findings/1.0
            === finding F1
            check: SEED-0001
            severity: major
            confidence: 0.9
            file: src/Lease.cs
            anchor: finally { _lock.Release(); }
            title: Released before the save
            --- harm
            Two people can save over each other.
            --- body
            The lease is released early.
            --- recommendation
            Release it after SaveChanges completes.
            === finding F2
            check: SEED-0001
            severity: minor
            confidence: 0.8
            file: src/Lease.cs
            anchor: _released = true;
            --- body
            Set after the release.
            === checks
            SEED-0001 finding F1, F2
            === end
            """;
        var document = AbfParser.Parse(text, new AbfParseOptions { Expect = AbfTypeRef.Parse("review-findings/1.0") });
        document.HasErrors.ShouldBeFalse(string.Join("; ", document.Diagnostics.Select(d => d.ToString())));
        var findings = ReviewFindingsDocument.From(document).ShouldNotBeNull().Findings;
        findings[0].Recommendation.ShouldBe("Release it after SaveChanges completes.");
        findings[1].Recommendation.ShouldBeNull();

        // GitHub #375: the harm opens the text everything else reads; a body that already says it is not doubled.
        findings[0].Harm.ShouldBe("Two people can save over each other.");
        findings[0].FullText.ShouldBe("Two people can save over each other.\n\nThe lease is released early.\n\n**Recommendation:** Release it after SaveChanges completes.");
        (findings[0] with { Body = "Two people can save over each other. The lease is released early.", Recommendation = null }).FullText
            .ShouldBe("Two people can save over each other. The lease is released early.");
        (findings[1].Harm, findings[1].FullText).ShouldBe((null, "Set after the release."));
    }
}
