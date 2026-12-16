using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #90: the open gate a run waits on, named for what it is.</summary>
[Category("Unit")]
public class ReviewOpenGateDtoTests
{
    [Test]
    [Arguments(ReviewGateKind.MergeGate, "merge-gate", "Merge gate")]
    [Arguments(ReviewGateKind.MergeGate, null, "Merge gate")]
    [Arguments(ReviewGateKind.ApprovalGate, null, "Approval gate")]
    [Arguments(ReviewGateKind.ReviewGate, "human-approve", "Approval gate")]
    [Arguments(ReviewGateKind.ReviewGate, "human-review", "Human review (bot-round limit)")]
    [Arguments(ReviewGateKind.DisputedFindings, "human-review", "Disputed findings")]
    [Arguments(ReviewGateKind.LearnProposal, null, "Learn proposal")]
    [Arguments(ReviewGateKind.ReviewGate, "security-signoff", "Gate security-signoff")]
    [Arguments(ReviewGateKind.ReviewGate, null, "Human review")]
    [Arguments(ReviewGateKind.ReviewGate, "", "Human review")]
    public void TitleFor_names_each_gate(ReviewGateKind kind, string? nodeId, string title) =>
        ReviewOpenGateDto.TitleFor(kind, nodeId).ShouldBe(title);

    private static readonly DateTime Opened = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static ReviewGate Gate(ReviewGateKind kind, string? nodeId, int minutes, ReviewQueueItemStatus status = ReviewQueueItemStatus.Unassigned,
        string? login = null, string? display = null) => new()
    {
        Id = Guid.NewGuid(), Kind = kind, NodeId = nodeId, Status = status, OpenedAt = Opened.AddMinutes(minutes),
        AssigneeLogin = login, AssigneeDisplayName = display,
    };

    [Test]
    public void From_takes_the_newest_open_gate_and_ignores_done_ones()
    {
        var older = Gate(ReviewGateKind.ApprovalGate, "human-approve", 0, ReviewQueueItemStatus.Assigned, "lee", "Lee Park");
        var newer = Gate(ReviewGateKind.ReviewGate, "human-review", 5, ReviewQueueItemStatus.Assigned, "erin");
        var doneNewest = Gate(ReviewGateKind.MergeGate, "merge-gate", 10, ReviewQueueItemStatus.Done);

        var open = ReviewOpenGateDto.From([older, doneNewest, newer]).ShouldNotBeNull();
        open.Id.ShouldBe(newer.Id);
        open.Title.ShouldBe("Human review (bot-round limit)");
        open.Assignee.ShouldBe("erin");
        open.OpenedAt.ShouldBe(newer.OpenedAt);

        ReviewOpenGateDto.From([older]).ShouldNotBeNull().Assignee.ShouldBe("Lee Park", "the display name wins over the login");
        ReviewOpenGateDto.From([doneNewest]).ShouldBeNull("a done gate is not open");
        ReviewOpenGateDto.From([]).ShouldBeNull();
    }

    [Test]
    public void GH287_the_open_gate_carries_the_team_it_waits_on()
    {
        var gate = Gate(ReviewGateKind.ApprovalGate, "human-approve", 0);
        gate.TeamKey = "acme/payments";
        ReviewOpenGateDto.From([gate]).ShouldNotBeNull().TeamKey.ShouldBe("acme/payments");
        ReviewOpenGateDto.From([Gate(ReviewGateKind.ApprovalGate, "human-approve", 0)]).ShouldNotBeNull().TeamKey.ShouldBeNull();
    }

    [Test]
    public void A_custom_gate_takes_its_workflow_node_title_and_keeps_its_id_only_without_one()
    {
        // CARD-2214 (GitHub #90 item 3): a custom gate falls back to the workflow node's own title.
        var signoff = new WorkflowNode("security-signoff", ReviewNodeKind.Gate, null, "Security signs off on auth changes.",
            new Dictionary<string, object?> { ["title"] = "Security sign-off" });
        var untitled = new WorkflowNode("legal-check", ReviewNodeKind.Gate, null, null, new Dictionary<string, object?>());
        var workflow = new WorkflowDefinition("custom", 1, [], [signoff, untitled], []);

        signoff.Title.ShouldBe("Security sign-off");
        untitled.Title.ShouldBeNull();
        ReviewOpenGateDto.TitleFor(ReviewGateKind.ReviewGate, "security-signoff", "Security sign-off").ShouldBe("Security sign-off");
        ReviewOpenGateDto.TitleFor(ReviewGateKind.ReviewGate, "security-signoff", "  ").ShouldBe("Gate security-signoff");
        ReviewOpenGateDto.TitleFor(ReviewGateKind.MergeGate, "merge-gate", "Ship it").ShouldBe("Merge gate", "a built-in kind keeps its name");

        ReviewOpenGateDto.From([Gate(ReviewGateKind.ReviewGate, "security-signoff", 0)], workflow).ShouldNotBeNull().Title.ShouldBe("Security sign-off");
        ReviewOpenGateDto.From([Gate(ReviewGateKind.ReviewGate, "legal-check", 0)], workflow).ShouldNotBeNull().Title.ShouldBe("Gate legal-check");
        ReviewOpenGateDto.From([Gate(ReviewGateKind.ReviewGate, "security-signoff", 0)]).ShouldNotBeNull().Title.ShouldBe("Gate security-signoff",
            "without the workflow the id is all there is");
    }
}
