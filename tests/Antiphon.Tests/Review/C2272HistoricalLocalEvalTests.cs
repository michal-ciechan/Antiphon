using Antiphon.Checkpoints;
using Antiphon.Server.Application.Review;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class C2272HistoricalLocalEvalTests
{
    private const string Suite = "pipeline-local";

    [Test]
    public void Seeds_and_replays_the_pipeline_local_eval()
    {
        var repoRoot = RepoPaths.FindRoot(AppContext.BaseDirectory);
        var evalRoot = Path.Combine(repoRoot, "docs", "features", "012-review-engine", "evals");
        ReviewEvals.Suites(evalRoot).ShouldContain(Suite, "Missing canonical pipeline-local eval suite");
        ReviewEvals.Load(evalRoot, Suite).Select(c => c.Name).ShouldBe(
            ["checkpoint-numbered-list", "tracker-claim-lock", "watch-input-deadline"]);
    }
}
