using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #381: <c>OutOfDiffFindings</c>, what a finding outside the diff does when the verifier links it to the change.</summary>
[Category("Unit")]
public sealed class ReviewOutOfDiffTests
{
    private const string AdviceFlag = "out-of-diff-advice";
    private const string GateFlag = "out-of-diff-gate";

    private static (string, string?) Verdict(ReviewSeverity severity, string? mode, double worth = 0.90, bool bypass = false, bool inDiff = false,
        string? atLeast = null, double? worthAdviceBelow = null) =>
        ReviewReviewSteps.VerifyOutcome(severity, bypass, new(0.90, worth, null, null),
            new() { OutOfDiffFindings = mode, OutOfDiffBlockAtLeast = atLeast, WorthAdviceBelow = worthAdviceBelow }, inDiff);

    [Test]
    public void The_mode_decides_only_for_a_finding_the_verifier_links_to_the_change()
    {
        foreach (var bypass in new[] { false, true })
        {
            Verdict(ReviewSeverity.Blocker, null, bypass: bypass).ShouldBe(("kept", AdviceFlag), "unset is advice");
            Verdict(ReviewSeverity.Blocker, "block", bypass: bypass).ShouldBe(("kept", null));
            Verdict(ReviewSeverity.Blocker, "blockersGate", bypass: bypass).ShouldBe(("kept", GateFlag));
            Verdict(ReviewSeverity.Blocker, "advice", bypass: bypass).ShouldBe(("kept", AdviceFlag), "advice that may keep its thread");
            Verdict(ReviewSeverity.Major, "blockersGate", bypass: bypass).ShouldBe(("kept", AdviceFlag), "below the severity that asks a person");
            Verdict(ReviewSeverity.Major, "blockersGate", bypass: bypass, atLeast: "major").ShouldBe(("kept", GateFlag));
            Verdict(ReviewSeverity.Minor, "blockersGate", bypass: bypass, atLeast: "major").ShouldBe(("kept", AdviceFlag));
            foreach (var mode in new[] { null, "advice", "blockersGate", "block" })
            {
                Verdict(ReviewSeverity.Blocker, mode, worth: 0.08, bypass: bypass, atLeast: "major").ShouldBe(("advice", AdviceFlag), $"unrelated, {mode}");
                Verdict(ReviewSeverity.Blocker, mode, bypass: bypass, inDiff: true).ShouldBe(("kept", null), $"in the diff, {mode}");
            }
        }

        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Blocker, false, new(0.90, 0.90, null, null), new(), inDiff: false, noDiffText: true)
            .ShouldBe(("kept", null), "a changed file the code host gave no diff for is not outside the PR");
        Verdict(ReviewSeverity.Major, "blockersGate", worth: 0.60, atLeast: "major", worthAdviceBelow: 0.70).ShouldBe(("advice", "worth-advice"),
            "a major too weak to block in the diff does not ask a person outside it");
    }

    private static ReviewFinding Waiting(string key, ReviewSeverity severity = ReviewSeverity.Blocker) => new()
    {
        Key = key, Severity = severity, Confidence = 0.95, VerifierFacts = 0.90, VerifierWorth = 0.90, RoundRaised = 1,
        Placement = "summary", Posted = true, Flags = [GateFlag],
    };

    [Test]
    public void A_finding_that_waits_for_a_person_does_not_block_and_is_named_in_the_reason_while_it_is_open()
    {
        var policy = new ReviewPolicySettings { OutOfDiffFindings = "blockersGate" };
        var (blocker, major) = (Waiting("F3"), Waiting("F1", ReviewSeverity.Major));
        ReviewRoundsPolicy.IsBlocking(blocker, 1, policy).ShouldBeFalse();
        ReviewRoundsPolicy.IsBlocking(blocker, 2, new()).ShouldBeFalse("the mode in force when it was raised stays with it");
        ReviewOutOfDiff.Reason([major, blocker]).ShouldBe("a blocker outside the diff needs a person's decision (F3, F1, OutOfDiffFindings)");
        ReviewOutOfDiff.Reason([major]).ShouldBe("a major outside the diff needs a person's decision (F1, OutOfDiffFindings)");
        ReviewFindingPlacementView.Describe(blocker, policy).Reason.ShouldContain("a person decides it at the human gate");
        ReviewCarriedFindings.Of([blocker], 2, policy, null).Single().NotBlocking.ShouldContain("a person decides it at the human gate");

        major.Placement = "below-bar";
        ReviewOutOfDiff.Reason([major]).ShouldBeNull("the round's bar hid it");
        blocker.Status = ReviewFindingStatus.Accepted;
        ReviewOutOfDiff.Reason([blocker]).ShouldBeNull("a person settled it");
        blocker.Status = ReviewFindingStatus.Open;
        blocker.Flags = [];
        ReviewOutOfDiff.Reason([blocker]).ShouldBeNull();
    }

    [Test]
    public void Advice_by_the_setting_does_not_read_as_weak_evidence()
    {
        var linked = Waiting("F1");
        linked.Flags = [AdviceFlag];
        ReviewFindingPlacementView.Describe(linked, new() { OutOfDiffFindings = "advice" }).Reason
            .ShouldContain("such a finding does not block here (OutOfDiffFindings advice)");
        (linked.Placement, linked.ExternalCommentId) = ("inline", "7");
        ReviewFindingPlacementView.Describe(linked, new()).Reason.ShouldContain("Shown as advice, not blocking");
        ReviewOutOfDiff.ThreadNote(linked).ShouldBe("Advice: it is outside this PR's diff and does not block approval.");
        (linked.Placement, linked.ExternalCommentId) = ("summary", null);
        linked.VerifierWorth = 0.08;
        ReviewFindingPlacementView.Describe(linked, new() { OutOfDiffFindings = "advice" }).Reason.ShouldContain("low worth 0.08");
    }

    [Test]
    public void An_unknown_value_stops_startup_and_a_repo_can_set_its_own()
    {
        var settings = new ReviewPolicySettings { OutOfDiffFindings = "gate", OutOfDiffBlockAtLeast = "minor" };
        settings.Repos["acme/repo"] = new() { OutOfDiffFindings = "nothing" };
        ReviewPolicySettingsValidator.Problems(settings).ShouldBe([
            "Review:Policy:OutOfDiffFindings 'gate' is not advice, blockersGate, block.",
            "Review:Policy:OutOfDiffBlockAtLeast 'minor' is not blocker, major.",
            "Review:Policy:Repos:acme/repo:OutOfDiffFindings 'nothing' is not advice, blockersGate, block.",
        ]);

        settings = new() { OutOfDiffBlockAtLeast = "major" };
        settings.Repos["acme/repo"] = new() { OutOfDiffFindings = "BlockersGate" };
        ReviewPolicySettingsValidator.Problems(settings).ShouldBeEmpty();
        var repo = settings.ForRepo("acme/repo").Policy;
        (ReviewOutOfDiff.Mode(repo), ReviewOutOfDiff.GateAtLeast(repo)).ShouldBe(("blockersGate", ReviewSeverity.Major));
        ReviewOutOfDiff.Mode(settings.ForRepo("acme/other").Policy).ShouldBe("advice");
    }
}
