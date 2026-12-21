using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #365: a simple-change rule's lane (<c>Checks</c>): the default workflow routes <c>simple-change[lane]</c> to select past
/// categorise, a regex finding of a lane check does not end the lane, and a blank lane entry stops startup.
/// </summary>
[Category("Unit")]
public class ReviewSimpleChangeLaneTests
{
    [Test]
    public void The_default_workflow_sends_a_lane_to_select_past_categorise_and_validates()
    {
        var workflow = ReviewWorkflowYaml.LoadDefault();

        var edge = workflow.Edges.Where(e => e.From == "simple-change" && e.Labels.Contains(ReviewIntakeSteps.LaneOutcome)).ShouldHaveSingleItem();
        edge.To.ShouldBe("select");
        workflow.Nodes.Single(n => n.Id == "simple-change").ListParam("outputs").ShouldBe(["simple", ReviewIntakeSteps.LaneOutcome, "normal"]);
        ReviewWorkflowValidator.Validate(workflow).Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Test]
    public void A_workflow_without_the_lane_edge_validates_unless_it_declares_the_lane()
    {
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var noEdge = workflow with { Edges = workflow.Edges.Where(e => !(e.From == "simple-change" && e.Label == "lane")).ToList() };

        ReviewWorkflowValidator.Validate(noEdge).Diagnostics.ShouldContain(d => d.Message == "Node 'simple-change' needs a route for 'lane'.");
        var undeclared = noEdge with
        {
            Nodes = noEdge.Nodes.Select(n => n.Id != "simple-change" ? n
                : n with { Params = new Dictionary<string, object?>(n.Params) { ["outputs"] = new List<object?> { "simple", "normal" } } }).ToList(),
        };
        ReviewWorkflowValidator.Validate(undeclared).Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Test]
    public void A_regex_finding_of_a_lane_check_does_not_end_the_lane()
    {
        var regex = new ReviewerOutput([Finding("kafka-semantic"), Finding("no-cr")], [], null, []);

        ReviewIntakeSteps.DeterministicNormalReason(null, regex, ["KAFKA-SEMANTIC", "no-cr"]).ShouldBeNull();
        var outside = ReviewIntakeSteps.DeterministicNormalReason(null, regex, ["kafka-semantic"]);
        outside.ShouldNotBeNull().Summary.ShouldBe("1 regex findings (config/kafka.yaml: no-cr): the normal review");
        ReviewIntakeSteps.DeterministicNormalReason(null, regex).ShouldNotBeNull().Summary.ShouldStartWith("2 regex findings");
        ReviewIntakeSteps.DeterministicNormalReason(new ReviewerOutput([Finding("eol")], [], null, []), null, ["eol"])
            .ShouldNotBeNull().Broken.ShouldBe("file conventions", "a file-convention finding is never a lane's");
    }

    [Test]
    public void A_blank_lane_check_stops_startup()
    {
        var rule = new ReviewSimpleChangeRule { Id = "kafka-client-tuning", Files = ["**/appsettings*.json"], Checks = ["kafka-values", " "] };

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { SimpleChange = [rule] })
            .ShouldBe(["Review:Policy:SimpleChange:0:Checks:1 (rule 'kafka-client-tuning') is empty; name a check id, or remove the entry."]);
    }

    private static AbfFinding Finding(string check) =>
        new($"R-{check}", check, "minor", 1, "config/kafka.yaml", "anchor", "body", check, [], null, null, 1);
}
