using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #198: the default structured rationale on a bot approval (change, checks, human-gate rules, path policy and risk tier, advice,
/// verify), folded after the first line and any #117 rationale. <c>Approval:RationaleDetail</c> minimal keeps today's body byte for
/// byte, standard (the default) gives counts and notable items, full lists everything.
/// </summary>
[Category("Unit")]
public sealed class ReviewApprovalDetailTests
{
    private const string FirstLine = "Approved by Antiphon: round 1 is clean and no rule needs a human.";

    /// <summary>The issue's example: a 3-file bugfix in a dev-only simulator, reach 1, contract 2, 8 checks all passed, nothing to verify.</summary>
    private static ApprovalDetailFacts Simulator() => new()
    {
        ChangeKind = "bugfix",
        Reach = 1,
        Contract = 2,
        Data = 1,
        Rollback = 1,
        Reversal = 1,
        Exposure = 1,
        Checks = Enumerable.Range(1, 8)
            .Select(i => new ApprovalDetailCheck($"C{i}", $"Check {i}", i <= 2 ? ReviewSeverity.Major : ReviewSeverity.Minor, "pass")).ToList(),
        GateRules = ["contract 2 < 4", "no human-required category", "size M not in LargeSizes"],
        NotChecked = ["author is new to the repo"],
        Tier = new ReviewRiskTierOutcome("low", 10, new ReviewLayerLabel("low", "dev-only simulator")) { Applied = true, Effect = "Majors and below are advice" },
        PathPolicies = [new ReviewPolicyAppliedLayer("repo", "acme/widgets:policyPaths[0]", null, true, Label: new("simulator", "Majors and Minors are advice"))],
        Verify = new ApprovalDetailVerify(Skipped: false, Kept: 0, Dropped: 0, Verified: false),
        Facts = [new ReviewFact("env", ["dev"], "path")],
    };

    [Test]
    public void Standard_folds_the_change_checks_rules_path_policy_advice_and_verify_into_one_short_block()
    {
        ReviewApprovalDetail.Render(Simulator(), ReviewApprovalDetail.Standard).ShouldBe("""
            <details>
            <summary>Why Antiphon approved: bugfix · 8 of 8 checks passed · no human-gate rule fired</summary>

            - **Change:** bugfix · categories: none · blast radius: reach 1, contract 2, data 1, rollback 1, reversal 1, exposure 1
            - **Checks:** 8 ran, 8 passed; notable: C1 (major, pass), C2 (major, pass)
            - **Human-gate rules** (policy: instance): none fired: contract 2 &#60; 4; no human&#45;required category; size M not in LargeSizes
            - **Path policy:** risk tier 'low': dev&#45;only simulator; Majors and below are advice · path policy 'simulator': Majors and Minors are advice
            - **Advice:** none open
            - **Verify:** nothing to verify

            </details>
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public void Full_lists_every_check_rule_and_fact_and_minimal_renders_nothing()
    {
        var full = ReviewApprovalDetail.Render(Simulator(), ReviewApprovalDetail.Full).ShouldNotBeNull();

        full.ShouldContain("\n  - C1 · Check 1 · major · pass\n");
        full.ShouldContain("\n  - C8 · Check 8 · minor · pass\n");
        full.ShouldContain("- **Human-gate rules** (policy: instance): none fired\n  - contract 2 &#60; 4\n");
        full.ShouldContain("\n  - not checked: author is new to the repo\n");
        full.ShouldContain("- **Path policy:** Risk tier 'low' applied: dev&#45;only simulator; Majors and below are advice. · Path policy 'simulator' applied");
        full.ShouldContain("- **Facts:** env dev (path)\n");
        full.ShouldNotContain("notable:");
        ReviewApprovalDetail.Render(Simulator(), ReviewApprovalDetail.Minimal).ShouldBeNull();
        ReviewApprovalDetail.Render(Simulator(), null).ShouldBeNull();
    }

    [Test]
    public void A_simple_change_with_advice_and_a_skipped_verifier_says_so()
    {
        var advice = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Minor, FilePath = "src/Lease.cs", LineStart = 14, Title = "Late flag" };
        var simple = new ApprovalDetailFacts { SimpleRules = ["image-bump"], GateRules = ["1 required facts allowed (RequireFacts)"], Advice = [advice] };

        var text = ReviewApprovalDetail.Render(simple, ReviewApprovalDetail.Standard).ShouldNotBeNull();

        text.ShouldContain("<summary>Why Antiphon approved: simple change · no model review · no human-gate rule fired</summary>");
        text.ShouldContain("- **Change:** simple change (image&#45;bump) · categories: none · blast radius: not scored\n");
        text.ShouldContain("- **Checks:** none: a simple change takes no model review\n");
        text.ShouldContain("- **Path policy:** none applied\n");
        text.ShouldContain("- **Advice:** approved over 1 open finding below the approval bar (F1 minor), listed above\n");
        text.ShouldContain("- **Verify:** not run: a simple change takes no model review\n");
        ReviewApprovalDetail.Render(simple with { Verify = new(Skipped: true, 0, 0, false), GatesEvaluated = false }, ReviewApprovalDetail.Standard)
            .ShouldNotBeNull().ShouldSatisfyAllConditions(
                t => t.ShouldContain("- **Verify:** the findings were not verified (no verifier is configured, or it failed)\n"),
                t => t.ShouldContain("- **Human-gate rules:** not evaluated"),
                t => t.ShouldContain("human-gate rules not evaluated</summary>"));
        ReviewApprovalDetail.Render(simple with { Verify = new(Skipped: false, Kept: 2, Dropped: 1, Verified: true) }, ReviewApprovalDetail.Standard)
            .ShouldNotBeNull().ShouldContain("- **Verify:** 3 findings checked: 2 kept, 1 disproved and dropped\n");
    }

    [Test]
    public void The_block_follows_the_configured_rationale_and_minimal_keeps_todays_body_byte_for_byte()
    {
        var advice = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Minor, FilePath = "src/Lease.cs", LineStart = 14, Title = "Late flag" };
        const string Footer = "Cost up to approval: $0.40";
        const string Paths = "Path policy 'simulator' applied: Majors and Minors are advice";
        var block = ReviewApprovalDetail.Render(Simulator(), ReviewApprovalDetail.Standard);

        ReviewDecideSteps.ApprovalBody(1, [advice], "No person needed.", Footer, Paths, block).ShouldBe(
            $"{FirstLine}\n\nNo person needed.\n\n{block}\n\n{Paths}\n\n"
            + "Approved over these open findings, below the approval bar (advice, not blocking):\n- F1 minor · `src/Lease.cs:14`: Late flag\n\n" + Footer);
        ReviewDecideSteps.ApprovalBody(1, [], detail: block).ShouldBe($"{FirstLine}\n\n{block}");
        // Minimal: Render gives no block, so the body is exactly what it was before #198.
        ReviewDecideSteps.ApprovalBody(1, [], "No person needed.", Footer, detail: ReviewApprovalDetail.Render(Simulator(), ReviewApprovalDetail.Minimal))
            .ShouldBe($"{FirstLine}\n\nNo person needed.\n\n{Footer}");
        ReviewDecideSteps.ApprovalBody(1, [], detail: null).ShouldBe(FirstLine);
    }

    [Test]
    public void RationaleDetail_defaults_to_standard_and_an_unknown_level_stops_startup_with_its_key()
    {
        ReviewApprovalDetail.Parse(null).ShouldBe(ReviewApprovalDetail.Standard);
        ReviewApprovalDetail.Parse(" FULL ").ShouldBe(ReviewApprovalDetail.Full);
        ReviewApprovalDetail.Parse("minimal").ShouldBe(ReviewApprovalDetail.Minimal);
        ReviewApprovalDetail.Parse("loud").ShouldBeNull();

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { Approval = new() { RationaleDetail = "full" } }).ShouldBeEmpty();
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            Approval = new() { RationaleDetail = "loud" },
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/widgets"] = new() { Approval = new() { RationaleDetail = "terse" } } },
        }).ShouldBe([
            "Review:Policy:Approval:RationaleDetail 'loud' is not minimal, standard, full.",
            "Review:Policy:Repos:acme/widgets:Approval:RationaleDetail 'terse' is not minimal, standard, full.",
        ]);
    }

    [Test]
    public void A_layer_setting_an_unknown_level_is_refused_and_a_known_one_applies()
    {
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new ReviewPolicyLayerInput("repo", "acme/widgets", System.Text.Json.Nodes.JsonNode.Parse("""{ "approval": { "rationaleDetail": "full" } }""")!.AsObject())]);
        ReviewPolicyLayering.ToSettings(resolved.Policy).Approval!.RationaleDetail.ShouldBe("full");

        Should.Throw<Antiphon.Server.Application.Exceptions.BadRequestException>(() => ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
                [new ReviewPolicyLayerInput("run", "overrides", System.Text.Json.Nodes.JsonNode.Parse("""{ "approval": { "rationaleDetail": "loud" } }""")!.AsObject(),
                    Strict: true)]))
            .Message.ShouldContain("RationaleDetail 'loud' is not minimal, standard, full");
    }
}
