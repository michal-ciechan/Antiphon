using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewActivationEvalTests
{
    [Test]
    public void C2183_A_regression_does_not_admit()
    {
        ReviewActivationEval.Allows(enabled: true, decision: ReviewLayerCandidateEvals.Regressed, pending: 0, skipped: 0, liveHash: "aa", candidateHash: "bb", holdLiveHash: "aa", holdCandidateHash: "bb").ShouldBeFalse();
    }
}
