using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #165 follow-up: a layer bundle at a ref as an eval variant kind, compared with the current pin. The variant gets a slug name from the
/// layer and the ref; the comparison waits for every case run, then regresses only when a must-find or must-not-post that held at the current pin
/// fails with the candidate (or a case is not scored with it); the table names both sides, the cases and how to compare in full.
/// </summary>
[Category("Unit")]
public class ReviewLayerCandidateEvalTests
{
    private static readonly ReviewEvalFinding Lease = new("F1", "src/Lease.cs", 12, ReviewSeverity.Major, "Released before the save", "", true);

    private static ReviewEvalRunState Run(ReviewRunStatus status, params ReviewEvalFinding[] findings) => new(Guid.NewGuid(), status, [], [], findings, 0.04m);

    private static ReviewEvalCase Golden()
    {
        var golden = new ReviewEvalCase { Name = "lease" };
        golden.Expect.MustFind.Add(new ReviewEvalFindingExpectation { File = "src/Lease.cs", MinSeverity = "major" });
        return golden;
    }

    [Test]
    public void A_candidate_gets_a_slug_variant_name_from_its_layer_and_ref_and_a_one_line_description()
    {
        var team = new ReviewBundleOverride { Layer = "team", Name = "acme/payments", Ref = "feature/stricter-money" };
        ReviewLayerCandidateEvals.VariantName(team).ShouldBe("layer-team-acme-payments-feature-stricter-money");
        ReviewLayerCandidateEvals.Describe(team).ShouldBe("team acme/payments at feature/stricter-money");

        var org = new ReviewBundleOverride { Layer = "Org", Ref = "antiphon/layer-merge-org", Sha = new string('a', 40) };
        ReviewLayerCandidateEvals.VariantName(org).ShouldBe("layer-org-aaaaaaaaaaaa", "a commit names the variant over the branch");
        ReviewLayerCandidateEvals.Describe(org).ShouldBe("org at antiphon/layer-merge-org (aaaaaaaaaaaa)");

        var longName = ReviewLayerCandidateEvals.VariantName(new ReviewBundleOverride { Layer = "facet", Name = "csharp", Ref = new string('x', 90) });
        longName.Length.ShouldBeLessThanOrEqualTo(64);
        ReviewEvals.IsSlug(longName).ShouldBeTrue(longName);
        longName.ShouldStartWith("layer-facet-csharp-xxx");

        new ReviewLayerCandidateEvalRequest("team", Ref: "  ").Candidate().Problem().ShouldBe("the team bundle candidate names no repo, path, ref or sha.");
    }

    [Test]
    public void The_comparison_waits_for_every_case_then_regresses_only_on_a_guarded_expectation_that_held_at_the_current_pin()
    {
        var golden = Golden();
        var pin = ReviewEvals.Summarise("pin00001", "golden", [ReviewEvals.Score(golden, Run(ReviewRunStatus.Closed, Lease))]);

        var running = ReviewEvals.Summarise("cand0001", "golden", [ReviewEvals.Score(golden, Run(ReviewRunStatus.Running))]);
        var pending = ReviewLayerCandidateEvals.Result(pin, running, "variant layer-team-x", "Title");
        (pending.Pending, pending.Decision, pending.Markdown).ShouldBe((1, (string?)null, (string?)null));

        var same = ReviewEvals.Summarise("cand0002", "golden", [ReviewEvals.Score(golden, Run(ReviewRunStatus.Closed, Lease))]);
        var clean = ReviewLayerCandidateEvals.Result(pin, same, "variant layer-team-x", "Eval evidence");
        clean.Decision.ShouldBe(ReviewLayerCandidateEvals.NoRegression);
        clean.Reasons.ShouldBeEmpty();
        clean.Summary.ShouldNotBeNull().ShouldStartWith("No regression on suite golden");
        var table = clean.Markdown.ShouldNotBeNull();
        table.ShouldStartWith("### Eval evidence\n");
        table.ShouldContain("| current pin | `pin00001` | 1/1 |");
        table.ShouldContain("| candidate (variant layer-team-x) | `cand0002` | 1/1 |");
        table.ShouldContain("| `lease` | passes | passes | - |");
        table.ShouldContain("GET /api/review-evals/compare?evals=pin00001,cand0002");

        var dropped = ReviewEvals.Summarise("cand0003", "golden", [ReviewEvals.Score(golden, Run(ReviewRunStatus.Closed))]);
        var regressed = ReviewLayerCandidateEvals.Result(pin, dropped, "variant layer-team-x", "Eval evidence");
        regressed.Regressed.ShouldBeTrue();
        regressed.Reasons.ShouldHaveSingleItem().ShouldStartWith("The case lease regresses: must find src/Lease.cs");
        regressed.Cases.ShouldHaveSingleItem().Regressions.ShouldHaveSingleItem();
        regressed.Markdown.ShouldNotBeNull().ShouldContain("| `lease` | passes | fails | regressed: must find src/Lease.cs");

        // A case the candidate did not score (its run is gone) is a regression too: the evidence does not cover it.
        var missing = ReviewEvals.Summarise("cand0004", "golden", [ReviewEvals.Score(golden, null)]);
        ReviewLayerCandidateEvals.Result(pin, missing, "v", "t").Reasons.ShouldHaveSingleItem().ShouldStartWith("The case lease was not scored with the candidate");
    }

    [Test]
    public void The_evidence_suite_defaults_to_the_golden_set_and_must_be_a_suite_folder_name()
    {
        var layers = new ReviewLayerSettings();
        (layers.EffectiveEvidenceSuite, layers.MergeEvidence).ShouldBe(("golden", false));
        layers.Problems().ShouldBeEmpty();
        new ReviewLayerSettings { EvidenceSuite = "../golden" }.Problems()
            .ShouldBe(["Review:Layers:EvidenceSuite ('../golden') is not a suite folder name (letters, digits, '-', '_' or '.')."]);
    }
}
