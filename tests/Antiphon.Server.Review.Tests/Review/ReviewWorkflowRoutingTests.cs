using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>Routing rules the executor applies to a pinned graph, whatever its node ids (GH-62 S3).</summary>
[Category("Unit")]
public class ReviewWorkflowRoutingTests
{
    [Test]
    public void C62S3_iteration_trigger_follows_the_base_drift_step_not_its_node_id()
    {
        var renamed = new WorkflowNode("drift-2", ReviewNodeKind.Decision, "BaseDriftCheck", null, new Dictionary<string, object?>());
        ReviewWorkflowRouting.IterationTrigger(renamed, "affected").ShouldBe("base-moved");

        // Another step's "affected" outcome is not a base move.
        var other = new WorkflowNode("base-drift", ReviewNodeKind.Code, "NeedsHumanApproval", null, new Dictionary<string, object?>());
        ReviewWorkflowRouting.IterationTrigger(other, "affected").ShouldBe("affected");
        ReviewWorkflowRouting.IterationTrigger(renamed, "push").ShouldBe("push");
    }
}
