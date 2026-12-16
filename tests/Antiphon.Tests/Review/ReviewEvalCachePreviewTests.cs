using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #294: the eval start's cache preview, and the nodes an eval puts on refresh.</summary>
[Category("Unit")]
public sealed class ReviewEvalCachePreviewTests
{
    private static ReviewEvalCacheStep Step(string node, bool usable, decimal cost, decimal saved = 0m) => new(node, "key-" + node, usable, cost, saved);

    private static readonly ReviewEvalCaseHistory Lease = new("lease", 1, Guid.NewGuid(), null,
        [Step("categorise", true, 0m, saved: 0.02m), Step("reviewer", true, 0.40m), Step("verify", false, 0.05m)]);

    [Test]
    public void Under_use_a_step_hits_when_its_answer_is_still_stored_and_a_miss_costs_its_call()
    {
        var preview = ReviewEvalCachePreviews.Estimate([("lease", 1), ("lease", 2)], [Lease], cacheOn: true, "use", []);

        preview.Runs.ShouldBe(2);
        preview.RunsWithoutHistory.ShouldBe(1, "repeat 2 has no earlier run");
        (preview.Steps, preview.ExpectedHits, preview.ExpectedMisses).ShouldBe((3, 2, 1));
        preview.EstimatedUsd.ShouldBe(0.05m, "verify's answer is gone, so it is paid for");
        preview.ExpectedSavedUsd.ShouldBe(0.42m, "categorise was itself served from the cache: its saving is its price");
        preview.Nodes.Select(n => (n.Node, n.Directive, n.Hits, n.Misses)).ShouldBe(
            [("categorise", "use", 1, 0), ("reviewer", "use", 1, 0), ("verify", "use", 0, 1)]);
    }

    [Test]
    public void Refresh_nodes_miss_while_the_rest_keep_the_directive_and_refresh_or_bypass_or_a_cache_off_hits_nothing()
    {
        var resample = ReviewEvalCachePreviews.Estimate([("lease", 1)], [Lease], cacheOn: true, "use", ["reviewer"]);

        resample.Nodes.Single(n => n.Node == "reviewer").ShouldBe(new ReviewEvalCachePreviewNode("reviewer", "refresh", 1, 0, 1, 0.40m));
        (resample.ExpectedHits, resample.ExpectedMisses, resample.EstimatedUsd).ShouldBe((1, 2, 0.45m));

        foreach (var (cacheOn, directive) in new[] { (true, "refresh"), (true, "bypass"), (false, "use") })
            ReviewEvalCachePreviews.Estimate([("lease", 1)], [Lease], cacheOn, directive, []).ExpectedHits.ShouldBe(0, $"{directive}, cache on {cacheOn}");
    }

    [Test]
    public void A_step_of_a_refresh_node_or_of_a_fan_out_over_one_runs_with_refresh_whatever_the_runs_directive()
    {
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var run = new ReviewRun { Id = Guid.NewGuid(), DryRun = true, ModelCache = "use" };
        var execution = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review", Iteration = 1 };

        ReviewModelCacheContext.Refreshes(workflow.Node("review")!, ["reviewer"]).ShouldBeTrue("the reviewer calls run in the review fan-out's step");
        ReviewModelCacheContext.Refreshes(workflow.Node("verify")!, ["verify"]).ShouldBeTrue();
        ReviewModelCacheContext.Refreshes(workflow.Node("categorise")!, ["reviewer"]).ShouldBeFalse();
        ReviewModelCacheContext.Refreshes(workflow.Node("review")!, null).ShouldBeFalse();
        ReviewModelCacheContext.ForStep(run, execution, null, refresh: true).Directive.ShouldBe("refresh");
        ReviewModelCacheContext.ForStep(run, execution, null).Directive.ShouldBe("use");
    }
}
