using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #155 follow-up: facts answer "is it true", not "should it block". A round row's <c>FactsBlock</c> keeps a finding placed on
/// the verifier's facts score from blocking unless its worth reaches a floor (<c>worthFloor</c>) or min(facts, worth) clears the bar
/// (<c>minFactsWorth</c>). The finding is still shown, as advice, and every summary says why. Unset keeps the behaviour before.
/// </summary>
[Category("Unit")]
public class ReviewFactsBlockTests
{
    private const string Held = "placed on facts 0.90, but worth 0.50 is below the blocking floor 0.60 (FactsBlock worthFloor)";

    /// <summary>The comment's policy: round 1 places on the verifier's facts score when it scored the finding.</summary>
    private static ReviewPolicySettings Policy(string? factsBlock = null, double? floor = null, double minConfidence = 0.5) => new()
    {
        Post =
        [
            new()
            {
                Round = 1, MinSeverity = "nit", MinConfidence = minConfidence, PlacementScore = "factsWhenVerified",
                FactsBlock = factsBlock, FactsBlockWorthAtLeast = floor,
            },
            new() { Round = 2, MinSeverity = "minor", MinConfidence = 0.65 },
        ],
    };

    /// <summary>The comment's finding: a minor the reviewer hedged at 0.30 that the verifier scored facts 0.90, worth 0.50.</summary>
    private static ReviewFinding Hedged(string key = "F2") => new()
    {
        Key = key, Severity = ReviewSeverity.Minor, Confidence = 0.3, VerifierFacts = 0.9, VerifierWorth = 0.5,
        PlacedBy = ReviewPlacementScore.Facts, Placement = ReviewPlacementNames.Inline, Posted = true, Status = ReviewFindingStatus.Open,
        RoundRaised = 1, FilePath = "src/Lease.cs", LineStart = 5, Title = "The trigger is unlikely",
        CreatedAt = new DateTime(2026, 12, 6, 20, 0, int.Parse(key[1..]), DateTimeKind.Utc),
    };

    [Test]
    public void Unset_a_finding_placed_on_its_facts_score_blocks_as_before()
    {
        new ReviewRoundBarSettings().FactsBlock.ShouldBeNull("unset is placement: the behaviour before");
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, Policy()).ShouldBeTrue();
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, Policy("placement")).ShouldBeTrue();
        ReviewRoundsPolicy.FactsBlockHold(Hedged(), 1, Policy()).ShouldBeNull();
        ReviewRoundsPolicy.FactsHeld([Hedged()], 1, Policy()).ShouldBeEmpty();
    }

    [Test]
    public void A_worth_floor_shows_the_finding_as_advice_and_blocks_only_at_or_above_the_floor()
    {
        var policy = Policy("worthFloor", 0.6);
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, policy).ShouldBeFalse("worth 0.50 is below the floor 0.60");
        ReviewRoundsPolicy.IsAdvice(Hedged(), 1, policy).ShouldBeTrue("it still clears the posting bar on facts 0.90: shown as advice");
        ReviewRoundsPolicy.FactsBlockHold(Hedged(), 1, policy).ShouldBe(Held);
        ReviewRoundsPolicy.IsBlocking(Hedged(), 2, policy).ShouldBeFalse("GitHub #200: carried on round 1's row, its rule still holds it back");
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, Policy("worthFloor", 0.5)).ShouldBeTrue("worth at the floor blocks");

        // Only findings placed on facts with a stored worth score are held back; blockers and bypass findings always block.
        var reviewer = Hedged();
        reviewer.VerifierFacts = null;
        reviewer.Confidence = 0.7;
        ReviewRoundsPolicy.IsBlocking(reviewer, 1, policy).ShouldBeTrue("placed on the reviewer's confidence");
        var older = Hedged();
        older.VerifierWorth = null;
        ReviewRoundsPolicy.IsBlocking(older, 1, policy).ShouldBeTrue("stored before the worth score was kept");
        var blocker = Hedged();
        blocker.Severity = ReviewSeverity.Blocker;
        ReviewRoundsPolicy.IsBlocking(blocker, 1, policy).ShouldBeTrue("an open blocker always blocks (D-21)");
        var bypass = Hedged();
        bypass.BypassesRoundBar = true;
        ReviewRoundsPolicy.IsBlocking(bypass, 1, policy).ShouldBeTrue("a bypass finding always blocks (D-35)");
    }

    [Test]
    public void Min_of_facts_and_worth_is_compared_with_the_posting_bar_and_the_approval_bar()
    {
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, Policy("minFactsWorth")).ShouldBeTrue("min(0.90, 0.50) clears the bar of 0.50");
        var strict = Policy("minFactsWorth", minConfidence: 0.55);
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, strict).ShouldBeFalse();
        ReviewRoundsPolicy.IsAdvice(Hedged(), 1, strict).ShouldBeTrue();
        ReviewRoundsPolicy.FactsBlockHold(Hedged(), 1, strict)
            .ShouldBe("placed on facts 0.90, but min(facts, worth 0.50) 0.50 is below 0.55 (FactsBlock minFactsWorth)");

        var approval = Policy("minFactsWorth");
        approval.Approval = new ReviewApprovalSettings { BlockMinConfidence = 0.6 };
        ReviewRoundsPolicy.IsBlocking(Hedged(), 1, approval).ShouldBeFalse();
        ReviewRoundsPolicy.FactsBlockHold(Hedged(), 1, approval)
            .ShouldBe("placed on facts 0.90, but min(facts, worth 0.50) 0.50 is below 0.60 (FactsBlock minFactsWorth)");
    }

    [Test]
    public void The_summaries_say_a_shown_finding_does_not_block_and_why()
    {
        var policy = Policy("worthFloor", 0.6);
        var major = Hedged("F1");
        major.Severity = ReviewSeverity.Major;
        major.VerifierWorth = 0.8;
        ReviewRoundsPolicy.FactsHeld([major, Hedged()], 1, policy).ShouldBe([$"F2 minor: {Held}"]);

        // The review summary on the PR; with the rule off the body is unchanged.
        Render(policy, [major, Hedged()]).ShouldContain($"\n**Shown, not blocking** · F2 minor: {Held}\n");
        Render(Policy(), [major, Hedged()]).ShouldNotContain("Shown, not blocking");

        // A carried finding says why it does not block, and the run page's placement reason too.
        var carried = ReviewCarriedFindings.Of([Hedged()], 2, policy, null).ShouldHaveSingleItem();
        carried.Blocking.ShouldBeFalse();
        ReviewCarriedFindings.Line(carried).ShouldBe($"F2 minor, no fix check this round, advice, {Held}");
        ReviewFindingPlacementView.Describe(Hedged(), policy).Reason.ShouldEndWith($" Shown as advice, not blocking: {Held}.");
        ReviewFindingPlacementView.Describe(Hedged(), Policy()).Reason.ShouldNotContain("not blocking");

        // The bot approval's advice list and its structured rationale (GitHub #198); without reasons both are as before.
        var why = new Dictionary<string, string> { ["F2"] = Held };
        ReviewDecideSteps.ApprovalBody(1, [Hedged()], adviceWhy: why).ShouldEndWith(
            $"Approved over these open findings, which do not block (advice):\n- F2 minor · `src/Lease.cs:5`: The trigger is unlikely ({Held})");
        ReviewDecideSteps.ApprovalBody(1, [Hedged()]).ShouldContain("below the approval bar (advice, not blocking)");
        ReviewApprovalDetail.Render(new ApprovalDetailFacts { Advice = [Hedged()], AdviceWhy = why }, ReviewApprovalDetail.Standard)!
            .ShouldContain($"- **Advice:** approved over 1 open finding that does not block (F2 minor: {Held}), listed above");
        ReviewApprovalDetail.Render(new ApprovalDetailFacts { Advice = [Hedged()] }, ReviewApprovalDetail.Standard)!
            .ShouldContain("- **Advice:** approved over 1 open finding below the approval bar (F2 minor), listed above");
    }

    [Test]
    public void Bad_values_are_refused_with_their_key_and_an_unset_rule_leaves_the_policy_tree_as_it_was()
    {
        ReviewPolicySettingsValidator.Problems(Policy("worthFloor", 0.6)).ShouldBeEmpty();
        ReviewPolicySettingsValidator.Problems(Policy("minFactsWorth")).ShouldBeEmpty();
        ReviewPolicySettingsValidator.Problems(Policy("WorthFloor", 0.6))
            .ShouldBe(["Review:Policy:Post:0:FactsBlock 'WorthFloor' is not placement, worthFloor, minFactsWorth."]);
        ReviewPolicySettingsValidator.Problems(Policy("worthFloor"))
            .ShouldBe(["Review:Policy:Post:0:FactsBlock worthFloor needs FactsBlockWorthAtLeast (0 to 1)."]);
        ReviewPolicySettingsValidator.Problems(Policy("worthFloor", 1.5))
            .ShouldBe(["Review:Policy:Post:0:FactsBlockWorthAtLeast must be between 0 and 1."]);

        var tree = ReviewPolicyLayering.Tree(new ReviewPolicySettings());
        tree["post"]!.AsArray().ShouldAllBe(row => !row!.AsObject().ContainsKey("factsBlock"), "unset, no policy hash moves");
        tree["post"]![0]!["factsBlock"] = "worthFloor";
        tree["post"]![0]!["factsBlockWorthAtLeast"] = 0.6;
        var layered = ReviewRoundsPolicy.BarFor(ReviewPolicyLayering.ToSettings(tree), 1);
        layered.FactsBlock.ShouldBe("worthFloor");
        layered.FactsBlockWorthAtLeast.ShouldBe(0.6);
    }

    private static string Render(ReviewPolicySettings policy, IReadOnlyList<ReviewFinding> inline)
    {
        var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, new ReviewRun { Round = 1, Subject = new ReviewSubject { Repo = "acme/widgets" } },
            new ReviewIteration { Iteration = 1 }, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        return ReviewSummaryRenderer.Render(walk, walk.Workflow.Node("publish")!, null, null, inline, [], 0, null, false).Body.ReplaceLineEndings("\n");
    }
}
