using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #200: a later round no longer drops earlier-round findings that nothing fixed or dismissed. Each keeps the bar (and the
/// score) of the round that raised it (<c>Rounds:CarryForward raisedRound</c>, the default; <c>currentRound</c> is the old rule),
/// the route, gate summary and publish summary list every carried finding with its fix verdict by the same rule, and startup warns
/// when <c>Post</c> rows compare different placement scores.
/// </summary>
[Category("Unit")]
public class ReviewCarryForwardTests
{
    /// <summary>The issue's policy: round 1 places on the verifier's facts score, round 2 (minor at 0.65) on the reviewer's.</summary>
    private static ReviewPolicySettings Policy(string? carryForward = null) => new()
    {
        Post =
        [
            new() { Round = 1, MinSeverity = "nit", MinConfidence = 0.5, MaxNits = 5, NitsInline = false, PlacementScore = "facts" },
            new() { Round = 2, MinSeverity = "minor", MinConfidence = 0.65 },
        ],
        Rounds = carryForward is null ? null : new() { CarryForward = carryForward },
    };

    /// <summary>Round 1's findings as the issue saw them in round 2: F4 and F6 fixed, F1-F3 and F5 still open.</summary>
    private static List<ReviewFinding> RoundOne() =>
    [
        Finding("F1", ReviewSeverity.Major, reviewer: 0.6, facts: 0.9, ReviewPlacementNames.Inline),
        Finding("F2", ReviewSeverity.Minor, reviewer: 0.5, facts: 0.8, ReviewPlacementNames.Inline),
        Finding("F3", ReviewSeverity.Minor, reviewer: 0.45, facts: 0.7, ReviewPlacementNames.Summary),
        Finding("F4", ReviewSeverity.Major, reviewer: 0.9, facts: 0.9, ReviewPlacementNames.Inline, ReviewFindingStatus.Fixed),
        Finding("F5", ReviewSeverity.Major, reviewer: 0.55, facts: 0.75, ReviewPlacementNames.Summary),
        Finding("F6", ReviewSeverity.Minor, reviewer: 0.9, facts: 0.9, ReviewPlacementNames.Inline, ReviewFindingStatus.Fixed),
        // A nit over round 1's cap: placed below the bar, never shown to the author.
        Finding("F7", ReviewSeverity.Nit, reviewer: 0.9, facts: 0.9, ReviewPlacementNames.BelowBar),
    ];

    private static readonly FixVerifyReport Report = new("range", null, new string('a', 40), new string('b', 40),
    [
        Verdict("F1", FixVerifyVerdicts.Unverified, 0.6),
        Verdict("F2", FixVerifyVerdicts.Untouched, null),
        Verdict("F3", FixVerifyVerdicts.NotFixed, 0.87),
        Verdict("F4", FixVerifyVerdicts.Fixed, 0.95),
        Verdict("F5", FixVerifyVerdicts.Unverified, 0.6),
        Verdict("F6", FixVerifyVerdicts.Fixed, 0.9),
    ]);

    [Test]
    public void A_later_round_keeps_each_open_finding_on_the_bar_and_score_of_the_round_that_raised_it()
    {
        var findings = RoundOne();
        findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, 2, Policy())).Select(f => f.Key)
            .ShouldBe(["F1", "F2", "F3", "F5"], "placed on facts scores of 0.70-0.90 in round 1, nothing fixed or dismissed them");
        findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, 2, Policy("currentRound"))).ShouldBeEmpty(
            "the old rule: round 2's row compares the reviewer's 0.45-0.60, so every one dropped out");
        var (bar, score, carried) = ReviewRoundsPolicy.HeldTo(findings[0], 2, Policy());
        (bar.Round, score, carried).ShouldBe((1, 0.9, true), "round 1's row and the facts score it placed F1 on");
        Policy().EffectiveCarryForward.ShouldBe("raisedRound", "the issue's default");

        // A person or the fix check changing its state is what releases it; WillFix and Disputed are still open.
        findings[0].Status = ReviewFindingStatus.Dismissed;
        ReviewRoundsPolicy.IsBlocking(findings[0], 2, Policy()).ShouldBeFalse();
        findings[1].Status = ReviewFindingStatus.Disputed;
        ReviewRoundsPolicy.IsBlocking(findings[1], 2, Policy()).ShouldBeTrue();
        // A finding raised this round is held to this round's row, as before.
        var fresh = Finding("F8", ReviewSeverity.Minor, reviewer: 0.6, facts: 0.9, ReviewPlacementNames.BelowBar);
        fresh.RoundRaised = 2;
        ReviewRoundsPolicy.IsBlocking(fresh, 2, Policy()).ShouldBeFalse();
    }

    [Test]
    public void The_route_gate_and_publish_summaries_list_every_carried_finding_with_its_fix_verdict()
    {
        var carried = ReviewCarriedFindings.Of(RoundOne(), 2, Policy(), Report);
        carried.Select(c => c.Key).ShouldBe(["F1", "F2", "F3", "F5"], "the fixed F4 and F6 and the never-posted F7 are not carried");
        carried.ShouldAllBe(c => c.Blocking);
        ReviewCarriedFindings.Describe(carried).ShouldBe("carried from round 1: F1 major, fix not verified (p=0.60); "
            + "F2 minor, fix not verified (its files are unchanged); F3 minor, not fixed (p=0.87); F5 major, fix not verified (p=0.60)");
        ReviewCarriedFindings.SummarySection(carried)!.ShouldStartWith("**Still open from earlier rounds** · carried from round 1: F1 major");

        var facts = new GateSummaryFacts(2, 2, ReviewGateKind.ReviewGate, ["the workflow routes here"], null, null,
            carried.Where(c => c.Blocking).Select(c => c.Key).ToList(), [new("F4", null), new("F6", null)]) { Carried = carried };
        ReviewGateSummary.Outcome(facts).ShouldBe("4 open findings above the bar (F1, F2, F3, F5); F4 fixed, F6 fixed; "
            + ReviewCarriedFindings.Describe(carried));

        // The old rule still lists them, says why none blocks, and the outcome no longer reads as clean.
        var current = ReviewCarriedFindings.Of(RoundOne(), 2, Policy("currentRound"), Report);
        current.Select(c => (c.Key, c.Blocking)).ShouldBe([("F1", false), ("F2", false), ("F3", false), ("F5", false)]);
        ReviewCarriedFindings.Line(current[3]).ShouldBe("F5 major, fix not verified (p=0.60), below round 2's bar (Rounds:CarryForward currentRound)");
        ReviewGateSummary.Outcome(facts with { OpenKeys = [], Carried = current })
            .ShouldStartWith("no open findings above the bar (F4 fixed, F6 fixed); carried from round 1: F1 major");
        ReviewGateSummary.Outcome(facts with { OpenKeys = [], Fixed = [], Carried = [] }).ShouldBe("no open findings");
    }

    [Test]
    public void An_unknown_carry_forward_is_refused_and_a_layer_can_set_it_without_moving_an_unset_policy()
    {
        ReviewPolicySettingsValidator.Problems(Policy("raised")).ShouldBe(
            ["Review:Policy:Rounds:CarryForward 'raised' is not raisedRound, currentRound."]);
        var repo = new ReviewPolicySettings { Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/legacy"] = new() { Rounds = new() { CarryForward = "currentRound" } } } };
        ReviewPolicySettingsValidator.Problems(repo).ShouldBeEmpty();
        repo.ForRepo("acme/legacy").Policy.EffectiveCarryForward.ShouldBe("currentRound");
        repo.ForRepo("acme/widgets").Policy.EffectiveCarryForward.ShouldBe("raisedRound");

        ReviewPolicyLayering.Tree(new ReviewPolicySettings()).ContainsKey("rounds").ShouldBeFalse("unset, it leaves the policy tree as it was");
        var tree = ReviewPolicyLayering.Tree(new ReviewPolicySettings());
        tree["rounds"] = new System.Text.Json.Nodes.JsonObject { ["carryForward"] = "currentRound" };
        ReviewPolicyLayering.ToSettings(tree).EffectiveCarryForward.ShouldBe("currentRound");
    }

    [Test]
    public void Startup_warns_when_post_rows_compare_different_placement_scores()
    {
        ReviewPolicySettingsValidator.Warnings(new ReviewPolicySettings()).ShouldBeEmpty("every default row compares the reviewer's confidence");
        ReviewPolicySettingsValidator.Warnings(Policy()).ShouldBe(
        [
            "Review:Policy:Post rows use different PlacementScore values (round 1: facts; round 2: reviewer), so a finding placed on one "
            + "score can be compared with another in a later round. Rounds:CarryForward raisedRound holds each open finding to the row "
            + "and score of the round that raised it.",
        ]);
        ReviewPolicySettingsValidator.Warnings(Policy("currentRound")).ShouldHaveSingleItem()
            .ShouldEndWith("With Rounds:CarryForward currentRound an open finding can drop below a later row's bar without being fixed.");

        // Under MergeLists one configured row merges into the default rows by round.
        var merged = new ReviewPolicySettings { MergeLists = true, Post = [new() { Round = 1, MinSeverity = "nit", MinConfidence = 0.5, PlacementScore = "max" }] };
        ReviewPolicySettingsValidator.Warnings(merged).ShouldHaveSingleItem().ShouldContain("(round 1: max; rounds 2, 3: reviewer)");
        ReviewPolicySettingsValidator.Problems(merged).ShouldBeEmpty("a warning, not a refusal");
    }

    private static ReviewFinding Finding(string key, ReviewSeverity severity, double reviewer, double facts, string placement,
        ReviewFindingStatus status = ReviewFindingStatus.Open) => new()
    {
        Key = key,
        Severity = severity,
        Confidence = reviewer,
        VerifierFacts = facts,
        PlacedBy = ReviewPlacementScore.Facts,
        Placement = placement,
        Posted = placement != ReviewPlacementNames.BelowBar,
        Status = status,
        RoundRaised = 1,
        CreatedAt = new DateTime(2026, 12, 1, 9, 0, int.Parse(key[1..]), DateTimeKind.Utc),
    };

    private static FixVerdict Verdict(string key, string verdict, double? confidence) =>
        new(key, verdict, confidence, null, null, false, null, null, null, null);
}
