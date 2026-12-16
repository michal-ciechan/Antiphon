using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #167: each finding says where publish put it (inline, summary, belowBar, notPosted), why, and the round bar applied,
/// read from the placement #155 stores on it; and an execution's stored output is served redacted and bounded.
/// </summary>
[Category("Unit")]
public sealed class ReviewFindingPlacementViewTests
{
    private static readonly ReviewPolicySettings Policy = new()
    {
        Post =
        [
            new ReviewRoundBarSettings { Round = 1, MinSeverity = "nit", MinConfidence = 0.5, NitsInline = false },
            new ReviewRoundBarSettings { Round = 2, MinSeverity = "major", MinConfidence = 0.7, MaxNits = 0 },
        ],
    };

    private static ReviewFinding Finding(string? placement, ReviewSeverity severity = ReviewSeverity.Major, double confidence = 0.8,
        int round = 1, bool posted = true) => new()
    {
        Id = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Key = "F1",
        Severity = severity,
        Confidence = confidence,
        RoundRaised = round,
        Posted = posted,
        Placement = placement,
        PlacedBy = placement is null ? null : ReviewPlacementScore.Reviewer,
        FilePath = "src/Cache.cs",
        Title = "stale",
    };

    [Test]
    public void An_inline_finding_names_the_bar_it_cleared_and_the_score_compared()
    {
        var view = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline, confidence: 0.82), Policy);

        view.Placement.ShouldBe(ReviewFindingPlacementView.Inline);
        view.Reason.ShouldBe("Cleared round 1's bar (major at least nit, reviewer's confidence 0.82 at least 0.50); its line is in the diff.");
        view.RoundBar.ShouldBe(new ReviewRoundBarDto(1, 1, "nit", 0.5, ReviewPlacementScore.Reviewer, false, null, 0.82, ReviewPlacementScore.Reviewer));
    }

    [Test]
    public void Below_bar_findings_say_which_rule_kept_them_back()
    {
        var low = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.BelowBar, confidence: 0.6, round: 2), Policy);
        low.Placement.ShouldBe(ReviewFindingPlacementView.BelowBar);
        low.Reason.ShouldBe("The reviewer's confidence 0.60 is below round 2's minimum 0.70: stored, not posted.");
        low.RoundBar!.Row.ShouldBe(2);

        var minor = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.BelowBar, ReviewSeverity.Minor, round: 3), Policy);
        minor.Reason.ShouldBe("minor is below round 3's minimum severity major: stored, not posted.");
        minor.RoundBar!.ShouldSatisfyAllConditions(b => b.Round.ShouldBe(3), b => b.Row.ShouldBe(2));

        var facts = Finding(ReviewPlacementNames.BelowBar, round: 2);
        facts.PlacedBy = ReviewPlacementScore.Facts;
        facts.VerifierFacts = 0.4;
        ReviewFindingPlacementView.Describe(facts, Policy).Reason
            .ShouldBe("The verifier's facts score 0.40 is below round 2's minimum 0.70: stored, not posted.");
    }

    [Test]
    public void Summary_findings_say_why_they_are_not_inline()
    {
        var nit = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Summary, ReviewSeverity.Nit), Policy);
        nit.Placement.ShouldBe(ReviewFindingPlacementView.Summary);
        nit.Reason.ShouldBe("A nit that cleared round 1's bar; the round lists nits in the summary (nitsInline: false).");

        var worth = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Summary, ReviewSeverity.Minor), Policy,
            new ReviewVerification(0.9, 0.3, null, null));
        worth.Reason.ShouldBe("Cleared round 1's bar, but the verifier rated it worth 0.30, below 0.50: listed in the summary only.");

        ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Summary), Policy).Reason.ShouldContain("its line is not in the diff");
    }

    /// <summary>GitHub #193: with WorthDemotedInline, an in-diff finding the worth rule demoted is inline, and the run page says it is advice.</summary>
    [Test]
    public void An_inline_finding_posted_as_advice_says_why()
    {
        var advice = new ReviewPolicySettings { Post = Policy.Post, WorthDemotedInline = true };
        var low = new ReviewVerification(0.9, 0.4, null, null);
        ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline, ReviewSeverity.Minor), advice, low).Reason.ShouldBe(
            "Cleared round 1's bar (minor at least nit, reviewer's confidence 0.80 at least 0.50); its line is in the diff."
            + " Posted as advice: the verifier rated it worth 0.40, below 0.50 (WorthDemotedInline).");

        ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline, ReviewSeverity.Minor), Policy, low).Reason
            .ShouldNotContain("advice", Case.Insensitive, "the switch is off by default");
        ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline), advice, low).Reason
            .ShouldNotContain("advice", Case.Insensitive, "a major is never demoted by worth");
    }

    [Test]
    public void Unplaced_imported_dry_run_and_legacy_findings_are_named()
    {
        ReviewFindingPlacementView.Describe(Finding(null, posted: false), Policy).Placement.ShouldBe(ReviewFindingPlacementView.NotPosted);

        var external = Finding(null);
        external.Flags = [ReviewThreadSync.ExternalFlag];
        var imported = ReviewFindingPlacementView.Describe(external, Policy);
        imported.Placement.ShouldBe(ReviewFindingPlacementView.NotPosted);
        imported.Reason.ShouldContain("imported from the code host");

        var dryRun = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline, posted: false), Policy);
        dryRun.Placement.ShouldBe(ReviewFindingPlacementView.Inline);
        dryRun.Reason.ShouldEndWith("Kept in Antiphon, not posted to the code host (a dry run, or the host takes no reviews).");

        var legacyInline = Finding(null);
        legacyInline.ExternalCommentId = "c-1";
        ReviewFindingPlacementView.Describe(legacyInline, Policy).Placement.ShouldBe(ReviewFindingPlacementView.Inline);
        ReviewFindingPlacementView.Describe(Finding(null), Policy).Placement.ShouldBe(ReviewFindingPlacementView.Summary);

        var proxied = ReviewFindingPlacementView.Describe(Finding(ReviewPlacementNames.Inline), Policy, proxied: true);
        proxied.Reason.ShouldEndWith("posted as a thread on a proxy diff line (its own line is not in the diff).");
    }

    [Test]
    public void The_finding_dto_carries_placement_reason_and_bar_and_no_bar_without_a_policy()
    {
        var dto = ReviewService.ToDto(Finding(ReviewPlacementNames.BelowBar, confidence: 0.6, round: 2), Policy);
        dto.Placement.ShouldBe("belowBar");
        dto.PlacementReason.ShouldStartWith("The reviewer's confidence 0.60");
        dto.RoundBar!.MinConfidence.ShouldBe(0.7);

        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.ShouldContain("\"placement\":\"belowBar\"");
        json.ShouldContain("\"placementReason\":");
        json.ShouldContain("\"roundBar\":{\"round\":2,\"row\":2,");

        var bare = ReviewService.ToDto(Finding(ReviewPlacementNames.Inline));
        bare.Placement.ShouldBe("inline");
        bare.RoundBar.ShouldBeNull();
        bare.PlacementReason.ShouldBe("Cleared round 1's bar; its line is in the diff.");
    }

    [Test]
    public void An_execution_output_is_redacted_and_bounded()
    {
        var output = """{"inline":["F1"],"summaryOnly":[],"belowBar":["F2"],"token":"tok-123","nested":{"api_key":"k-9","note":"kept"}}""";
        var whole = ReviewExecutionArtifactReadService.StoredOutput(Execution(output), 64 * 1024);
        whole.Truncated.ShouldBeFalse();
        whole.Text.ShouldBeNull();
        var root = whole.Output!.Value;
        root.GetProperty("inline")[0].GetString().ShouldBe("F1");
        root.GetProperty("token").GetString().ShouldBe("***");
        root.GetProperty("nested").GetProperty("api_key").GetString().ShouldBe("***");
        root.GetProperty("nested").GetProperty("note").GetString().ShouldBe("kept");
        whole.Bytes.ShouldBeGreaterThan(0);

        var cut = ReviewExecutionArtifactReadService.StoredOutput(Execution(output), 20);
        cut.Truncated.ShouldBeTrue();
        cut.Output.ShouldBeNull();
        cut.Text!.Length.ShouldBe(20);
        cut.Bytes.ShouldBe(whole.Bytes);
        cut.MaxBytes.ShouldBe(20);

        var none = ReviewExecutionArtifactReadService.StoredOutput(Execution(null), 1024);
        none.Output.ShouldBeNull();
        none.Text.ShouldBeNull();
        none.Truncated.ShouldBeFalse();
        none.Bytes.ShouldBe(0);
    }

    private static ReviewExecutionRef Execution(string? outputJson) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, ReviewNodeKind.Code, null, null, outputJson, default);
}
