using Antiphon.Server.Application.Review;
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
}
