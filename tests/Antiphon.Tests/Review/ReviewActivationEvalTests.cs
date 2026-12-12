using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewActivationEvalTests
{
    [Test]
    public void C2183_A_regression_does_not_admit()
    {
        ReviewActivationEval.Allows(enabled: true, decision: ReviewLayerCandidateEvals.Regressed, pending: 0, skipped: 0, liveHash: "aa", candidateHash: "bb", holdLiveHash: "aa", holdCandidateHash: "bb").ShouldBeFalse();

        const string clean = ReviewLayerCandidateEvals.NoRegression;
        ReviewActivationEval.Allows(true, clean, 1, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 1, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "aa", "bb", "aa", "bb").ShouldBeTrue();
        ReviewActivationEval.Allows(true, null, 0, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();
    }

    [Test]
    public void C2183_The_switch_off_admits_without_an_eval()
    {
        ReviewActivationEval.Allows(false, ReviewLayerCandidateEvals.Regressed, 1, 1, "live", "candidate", "old", "other").ShouldBeTrue();

        var settings = new ReviewActivationEvalSettings();
        settings.Enabled.ShouldBeFalse();
        settings.Suite.ShouldBeNull();
        settings.Problems().ShouldBeEmpty();
        settings.Suite = "../golden";
        settings.Problems().ShouldContain(problem => problem.Contains("Review:ActivationEval:Suite", StringComparison.Ordinal));
        settings.Suite = "golden-v2";
        settings.Problems().ShouldBeEmpty();
    }

    [Test]
    public void C2183_A_stale_live_hash_does_not_admit()
    {
        const string clean = ReviewLayerCandidateEvals.NoRegression;
        ReviewActivationEval.Allows(true, clean, 0, 0, "zz", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "aa", "bb", "aa", "cc").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "", "bb", "", "bb").ShouldBeFalse();
    }
}
