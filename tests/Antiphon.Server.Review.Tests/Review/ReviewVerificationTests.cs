using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewVerificationTests
{
    [Test]
    [Arguments(ReviewSeverity.Minor, false, 0.9, 0.1, "summary-only")]
    [Arguments(ReviewSeverity.Major, false, 0.9, 0.1, "kept")]
    [Arguments(ReviewSeverity.Blocker, false, 0.1, 0.9, "dropped")]
    [Arguments(ReviewSeverity.Minor, true, 0.1, 0.1, "kept")]
    [Arguments(ReviewSeverity.Minor, false, null, 0.1, "unverified")]
    [Arguments(ReviewSeverity.Minor, true, null, 0.1, "unverified")]
    [Arguments(ReviewSeverity.Minor, false, 0.9, null, "kept")]
    [Arguments(ReviewSeverity.Minor, false, 0.5, 0.5, "kept")]
    public void Facts_control_drops_and_worth_controls_minor_placement(
        ReviewSeverity severity, bool bypass, double? facts, double? worth, string expected)
    {
        ReviewReviewSteps.VerifyOutcome(severity, bypass, new(facts, worth, null, null), new ReviewPolicySettings(), inDiff: true).Outcome
            .ShouldBe(expected);
    }

    [Test]
    public void Repository_thresholds_override_independently_and_inherit_the_legacy_facts_fallback()
    {
        var settings = new ReviewPolicySettings { VerifyDropBelow = 0.6, WorthSummaryBelow = 0.3 };
        settings.Repos["acme/*"] = new() { FactsDropBelow = 0.4 };
        settings.Repos["acme/exact"] = new() { WorthSummaryBelow = 0.8 };
        var assessment = new ReviewVerification(0.55, 0.5, null, null);

        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("acme/exact").Policy, inDiff: true).Outcome
            .ShouldBe("dropped");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment with { Facts = 0.6 }, settings.ForRepo("acme/exact").Policy, inDiff: true).Outcome
            .ShouldBe("summary-only");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("acme/other").Policy, inDiff: true).Outcome
            .ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("other/repo").Policy, inDiff: true).Outcome
            .ShouldBe("dropped");
    }

    [Test]
    public void Invalid_thresholds_report_their_configuration_keys()
    {
        var settings = new ReviewPolicySettings { FactsDropBelow = double.NaN, WorthSummaryBelow = 0 };
        settings.Repos["acme/repo"] = new() { FactsDropBelow = 1, WorthSummaryBelow = 1.1 };

        ReviewPolicySettingsValidator.Problems(settings).ShouldBe([
            "Review:Policy:FactsDropBelow must be between 0 and 1.",
            "Review:Policy:Repos:acme/repo:WorthSummaryBelow must be between 0 and 1.",
        ]);
    }

    [Test]
    public void C267_a_major_below_the_opt_in_worth_floor_is_advice_and_blockers_and_bypass_findings_are_kept()
    {
        var off = new ReviewPolicySettings();
        var on = new ReviewPolicySettings { WorthAdviceBelow = 0.3 };
        var intended = new ReviewVerification(0.85, 0.1, "holds", "The PR description says it is a stated design choice.");

        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, off, inDiff: true).Outcome.ShouldBe("kept", "#108: off by default, a major whose facts hold is kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, on, inDiff: true).Outcome.ShouldBe("advice");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended with { Worth = 0.3 }, on, inDiff: true).Outcome.ShouldBe("kept", "below, not at, the floor");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Blocker, false, intended, on, inDiff: true).Outcome.ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, true, intended, on, inDiff: true).Outcome.ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, intended, on, inDiff: true).Outcome.ShouldBe("summary-only", "minors keep WorthSummaryBelow");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended with { Facts = 0.2 }, on, inDiff: true).Outcome.ShouldBe("dropped");

        var repo = new ReviewPolicySettings();
        repo.Repos["acme/policy"] = new() { WorthAdviceBelow = 0.2 };
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, repo.ForRepo("acme/policy").Policy, inDiff: true).Outcome.ShouldBe("advice");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, repo.ForRepo("acme/other").Policy, inDiff: true).Outcome.ShouldBe("kept");
    }

    [Test]
    public void C267_a_worth_advice_major_never_blocks_is_advice_and_its_placement_names_the_floor()
    {
        var policy = new ReviewPolicySettings { WorthAdviceBelow = 0.3 };
        var major = new ReviewFinding
        {
            Key = "F2", Severity = ReviewSeverity.Major, Confidence = 0.95, Status = ReviewFindingStatus.Open, FilePath = "policy.yaml",
            LineStart = 3, Title = "Settings move to tooling",
        };
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeTrue("not flagged: an above-bar open major blocks");

        major.Flags.Add(ReviewRoundsPolicy.WorthAdviceFlag);
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeFalse();
        ReviewRoundsPolicy.IsAdvice(major, 2, policy).ShouldBeTrue("posted and open, but advice");
        major.Status = ReviewFindingStatus.Dismissed;
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeFalse();

        var verification = new ReviewVerification(0.85, 0.1, null, null);
        ReviewFindingPlacementView.WorthDemoted(major, policy, verification).ShouldBe((0.1, 0.3));
        ReviewFindingPlacementView.WorthDemoted(major, new ReviewPolicySettings(), verification).ShouldBeNull("off: a major is never demoted");
        ReviewFindingPlacementView.AdviceNote(major, new ReviewPolicySettings { WorthAdviceBelow = 0.3, WorthDemotedInline = true }, verification)
            .ShouldBe("Advice: the verifier rated it worth 0.10, below 0.30.");
    }

    [Test]
    public void C267_an_out_of_range_advice_floor_reports_its_key()
    {
        var settings = new ReviewPolicySettings { WorthAdviceBelow = 1.5 };
        settings.Repos["acme/repo"] = new() { WorthAdviceBelow = -0.1 };

        ReviewPolicySettingsValidator.Problems(settings).ShouldBe([
            "Review:Policy:WorthAdviceBelow must be between 0 and 1.",
            "Review:Policy:Repos:acme/repo:WorthAdviceBelow must be between 0 and 1.",
        ]);
    }

    private const string Scope = "out-of-diff-advice";

    private static (string, string?) Verdict(double? facts, double? worth, bool bypass = false, bool inside = false,
        ReviewSeverity severity = ReviewSeverity.Major, ReviewPolicySettings? policy = null, string? reason = null) =>
        ReviewReviewSteps.VerifyOutcome(severity, bypass, new(facts, worth, reason, reason), policy ?? new() { OutOfDiffFindings = "block" }, inside);

    [Test]
    public void C2651_Verifier_scope()
    {
        foreach (var flag in new[] { "security", "Data-LOSS", "ordinary" })
        {
            var bypass = ReviewRoundsPolicy.IsBypass([flag], new());
            bypass.ShouldBe(flag != "ordinary");
            foreach (var facts in new[] { 0.50, 0.90 })
            {
                Verdict(facts, 0.08, bypass).ShouldBe(("advice", Scope), facts == 0.9 ? "strong-facts" : "endpoint");
                Verdict(facts, 0.08, bypass, inside: true).ShouldBe(("kept", null), "inside-security");
            }
            Verdict(0.49, 0.08, bypass).ShouldBe(("dropped", null), "disproved-bypass");
            Verdict(0.49, 0.08, bypass, inside: true).ShouldBe((bypass ? "kept" : "dropped", null));
        }
        foreach (var severity in new[] { ReviewSeverity.Nit, ReviewSeverity.Minor, ReviewSeverity.Blocker })
            Verdict(0.90, 0.08, severity: severity).ShouldBe(("advice", Scope));

        var custom = new ReviewPolicySettings { BypassCategories = ["payments"], OutOfDiffFindings = "block" };
        foreach (var flag in new[] { "payments", "security" })
        {
            var bypass = ReviewRoundsPolicy.IsBypass([flag], custom);
            Verdict(0.10, 0.90, bypass, inside: true, policy: custom).ShouldBe((flag == "payments" ? "kept" : "dropped", null));
            Verdict(0.10, 0.90, bypass, policy: custom).ShouldBe(("dropped", null));
        }
    }

    [Test]
    public void C2651_Evidence_boundaries()
    {
        foreach (var bypass in new[] { false, true })
        {
            Verdict(0.50, 0.90, bypass).ShouldBe(("advice", Scope), "facts-tie");
            Verdict(0.51, 0.50, bypass).ShouldBe(("kept", null), "worth-tie");
            Verdict(0.90, 0.50, bypass, reason: "unrelated").ShouldBe(("kept", null));
            Verdict(0.90, 0.49, bypass).ShouldBe(("advice", Scope));
            Verdict(0.90, 0.49, bypass, reason: "related").ShouldBe(("advice", Scope));
            Verdict(0.90, null, bypass).ShouldBe(("advice", Scope), "no-worth");
            foreach (var worth in new double?[] { null, 0.08, 0.90 })
            {
                Verdict(null, worth, bypass).ShouldBe(("unverified", Scope), "no-facts");
                Verdict(null, worth, bypass, inside: true).ShouldBe(("unverified", null));
            }
        }

        var settings = new ReviewPolicySettings { VerifyDropBelow = 0.60, OutOfDiffFindings = "block" };
        settings.Repos["acme/*"] = new() { FactsDropBelow = 0.40 };
        settings.Repos["acme/exact"] = new() { WorthSummaryBelow = 0.80 };
        foreach (var repo in new[] { "acme/exact", "acme/other", "other/repo" })
        {
            var resolved = settings.ForRepo(repo).Policy;
            Verdict(0.55, 0.90, policy: resolved).ShouldBe((repo == "acme/other" ? "kept" : "dropped", null), "repo-floor");
            Verdict(0.90, 0.70, policy: resolved).ShouldBe(repo == "acme/exact" ? ("advice", Scope) : ("kept", null));
        }

        var strict = new ReviewPolicySettings { WorthAdviceBelow = 0.70, WorthDemotedInline = true, OutOfDiffFindings = "block" };
        Verdict(0.90, 0.50, policy: strict).ShouldBe(("advice", "worth-advice"));
        Verdict(0.90, 0.50, bypass: true, policy: strict).ShouldBe(("kept", null));
        Verdict(0.90, 0.50, severity: ReviewSeverity.Blocker, policy: strict).ShouldBe(("kept", null));
        Verdict(0.90, 0.08, policy: strict).ShouldBe(("advice", Scope));
        Verdict(0.90, 0.08, inside: true, policy: strict).ShouldBe(("advice", "worth-advice"));
        Verdict(0.90, 0.08, inside: true, severity: ReviewSeverity.Minor).ShouldBe(("summary-only", null));
        ReviewFindingPlacementView.AdviceNote(new() { Severity = ReviewSeverity.Major }, strict, new(0.90, 0.08, null, null))
            .ShouldContain("worth 0.08");
    }

    private static ReviewFinding Scoped(string key, ReviewSeverity severity = ReviewSeverity.Major, bool security = false) => new()
    {
        Key = key, RoundRaised = 2, Severity = severity, Confidence = security ? 0.55 : 0.95, BypassesRoundBar = security,
        Flags = security ? [Scope, "security"] : [Scope], Status = ReviewFindingStatus.Open, Placement = "summary", Posted = true,
        Title = "Unrelated endpoint", FilePath = "api/Endpoint.cs", LineStart = 3, VerifierFacts = 0.50, VerifierWorth = 0.08,
    };

    [Test]
    public async Task C2651_Round_and_placement()
    {
        var security = Scoped("F6", security: true);
        var policy = new ReviewPolicySettings { WorthDemotedInline = true };
        ReviewRoundsPolicy.IsBlocking(security, 2, policy).ShouldBeFalse("scope-blocking");
        ReviewRoundsPolicy.IsAdvice(security, 2, policy).ShouldBeTrue();
        var bar = ReviewRoundsPolicy.BarFor(policy, 2);
        var nits = 0;
        ReviewRoundsPolicy.Place(security.Severity, 0.55, true, false, bar, ref nits).ShouldBe(ReviewPlacement.SummaryOnly);
        ReviewRoundsPolicy.Place(security.Severity, 0.55, false, false, bar, ref nits).ShouldBe(ReviewPlacement.BelowBar);
        security.Flags.Remove(Scope);
        ReviewRoundsPolicy.IsBlocking(security, 2, policy).ShouldBeTrue("real-bypass");

        var major = Scoped("F2");
        var blocker = Scoped("F1", ReviewSeverity.Blocker);
        ReviewCarriedFindings.Of([major], 3, policy, null).Single().NotBlocking.ShouldContain("outside", Case.Insensitive, "carry-reason");
        policy.WorthSummaryBelow = 0.01;
        foreach (var carry in new[] { "currentRound", "raisedRound" })
        {
            policy.Rounds = new() { CarryForward = carry };
            foreach (var row in new[] { major, blocker })
            foreach (var status in new[] { ReviewFindingStatus.Open, ReviewFindingStatus.WillFix, ReviewFindingStatus.Disputed })
            {
                row.Status = status;
                foreach (var round in new[] { 2, 3 })
                {
                    ReviewRoundsPolicy.IsBlocking(row, round, policy).ShouldBeFalse();
                    ReviewRoundsPolicy.IsAdvice(row, round, policy).ShouldBeTrue();
                }
            }
        }

        var real = Scoped("F3", ReviewSeverity.Blocker);
        foreach (var row in new[] { major, real })
        {
            row.Status = ReviewFindingStatus.Open;
            row.Flags.Remove(Scope);
            ReviewRoundsPolicy.IsBlocking(row, 2, policy).ShouldBeTrue();
            ReviewRoundsPolicy.IsBlocking(row, 2, new() { Approval = new() { BlockAtLeast = "none" } }).ShouldBeFalse();
        }
        blocker.Status = ReviewFindingStatus.Open;
        var host = new ScriptedCodeHost();
        var pr = host.Open(2651, "Lease", "dana", "base", "head", [], "");
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        using var services = new ServiceCollection().AddSingleton(Options.Create(new ReviewPolicySettings()))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts))).BuildServiceProvider();
        var store = ReviewTestPort.For<IReviewWalkStore>((name, _) => name == nameof(IReviewWalkStore.TrackedFindingsAsync)
            ? Task.FromResult(new List<ReviewFinding> { blocker, major, real }) : throw new NotSupportedException(name));
        var run = new ReviewRun { Round = 2, Subject = new() { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 2651 } };
        var walk = new ReviewWalk(services, store, null!, run, new() { Iteration = 2, HeadSha = "head" },
            ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider());
        var bot = walk.Workflow.Nodes.Single(n => n.Run == "BotApprove");
        Task<NodeResult> Approve() => ReviewDecideSteps.BotApproveAsync(walk, bot, new() { NodeId = bot.Id, Iteration = 2 }, CancellationToken.None);
        var result = await Approve();
        result.Kind.ShouldBe(NodeResultKind.Failed);
        result.Summary.ShouldContain("blocker F3 is open (D-21)", Case.Sensitive, "real-blocker");
        real.Status = ReviewFindingStatus.Fixed;
        ReviewRoundsPolicy.IsBlocking(real, 2, policy).ShouldBeFalse();
        (await Approve()).Summary.ShouldContain("finding F2 is open above the bar");
        pr.Approvals.ShouldBeEmpty();
    }

    [Test]
    public void C2651_Reasons()
    {
        var policy = new ReviewPolicySettings { WorthDemotedInline = true };
        var finding = Scoped("F6", security: true);
        var score = new ReviewVerification(0.50, 0.08, "sentinel", "sentinel");
        static void Incident(string reason, string label)
        {
            reason.ShouldContain("low worth 0.08", Case.Insensitive, label);
            reason.ShouldContain("outside this PR's diff", Case.Insensitive);
            reason.ShouldContain("advice", Case.Insensitive);
            reason.ShouldNotContain("sentinel");
            reason.Split("0.08").Length.ShouldBe(2);
        }

        Incident(ReviewFindingPlacementView.Describe(finding, policy, score).Reason, "incident-reason");
        Incident(ReviewFindingPlacementView.Describe(finding, policy).Reason, "stored");
        Incident(ReviewFindingPlacementView.NotInlineReason(finding, policy, score, "api/Endpoint.cs:3"), "not-inline");
        foreach (var evidence in new ReviewVerification[] { new(null, null, "sentinel", null), new(0.50, 0.90, null, null),
            new(0.90, null, null, "sentinel") })
        {
            var row = Scoped("F7");
            row.VerifierFacts = evidence.Facts;
            row.VerifierWorth = evidence.Worth;
            foreach (var reason in new[] { ReviewFindingPlacementView.Describe(row, policy, evidence, noDiff: true).Reason,
                ReviewFindingPlacementView.NotInlineReason(row, policy, evidence, "api/Endpoint.cs:3", noDiff: true) })
            {
                reason.ShouldContain("insufficient evidence", Case.Insensitive);
                reason.ShouldContain("no diff", Case.Insensitive);
                reason.ShouldNotContain("outside", Case.Insensitive);
                reason.ShouldNotContain("0.00");
                reason.ShouldNotContain("sentinel");
            }
        }

        using var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, new ReviewRun { Round = 2, Subject = new() { Repo = "acme/widgets" } },
            new() { Iteration = 2 }, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider());
        ReviewSummaryRenderer.RenderedSummary Render(bool details, ReviewFinding[] rows, string template = "{{findings}}")
        {
            policy.SummaryOnlyDetails = details;
            var node = walk.Workflow.Node("publish")! with { Params = new Dictionary<string, object?> { ["summaryTemplate"] = template } };
            return ReviewSummaryRenderer.Render(walk, node, null, null, [], rows, 0, null, false);
        }

        var plain = Scoped("F8");
        plain.Flags.Clear();
        finding.Title = "Endpoint </details>";
        var brief = Render(false, [finding, plain]).Body;
        Incident(brief, "short-reason");
        brief.ShouldContain("&#60;&#47;details&#62;");
        brief.ShouldEndWith("Unrelated endpoint");
        var full = Render(true, [finding]).Body;
        full.ShouldContain("<details>");
        Incident(full, "details");
        var nit = Scoped("F9", ReviewSeverity.Nit);
        nit.RoundRaised = 1;
        var shortNit = Render(true, [nit]).Body;
        shortNit.ShouldNotContain("<details>");
        Incident(shortNit, "nit");
        var many = Enumerable.Range(1, 7).Select(i => Scoped($"F{i}")).ToArray();
        foreach (var item in many)
            item.Body = new string('é', 5000);
        var fallback = Render(true, many, "{{unknown}}");
        System.Text.Encoding.UTF8.GetByteCount(fallback.Body).ShouldBeLessThanOrEqualTo(ReviewSummaryRenderer.MaxCustomBodyBytes);
        fallback.SummaryOnlyCount.ShouldBeInRange(1, many.Length - 1);
        foreach (var part in new[] { "<details>", "0.08", "</details>" })
            (fallback.Body.Split(part).Length - 1).ShouldBe(fallback.SummaryOnlyCount);

        finding.Posted = false;
        ReviewFindingPlacementView.Describe(finding, policy).Reason.ShouldContain("dry run");
        finding.Placement = ReviewPlacementNames.BelowBar;
        ReviewFindingPlacementView.Describe(finding, policy).Reason.ShouldContain("stored, not posted");
        finding.Posted = true;
        finding.Placement = null;
        ReviewFindingPlacementView.Describe(finding, policy).Reason.ShouldContain("before placements were recorded");
    }
}
