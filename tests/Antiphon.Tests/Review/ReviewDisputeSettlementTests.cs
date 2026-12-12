using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #228: settling a disputed finding. In-memory findings and a fake decision delegate. No database, no code host,
/// no clock wait, and no process start.
/// </summary>
[Category("Unit")]
public sealed class ReviewDisputeSettlementTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Major_dispute_opens_a_gate_and_stays_disputed()
    {
        var reply = new string('a', 400) + "UNCAPPED-TAIL";
        var finding = Disputed("F1", ReviewSeverity.Major, reply, ReviewReplyIntent.ByDesign);
        var gates = new List<ReviewGate>();

        var result = await ReviewDisputeSettlement.ApplyAsync([finding], gates, new ReviewPolicySettings(), null, Now);

        result.Opened.Count.ShouldBe(1);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var gate = result.Opened[0];
        gate.Kind.ShouldBe(ReviewGateKind.DisputedFindings);
        gate.Reasons.ShouldBe(["F1"]);
        result.Events.Any(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker).ShouldBeFalse();
        finding.Events.Any(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker).ShouldBeFalse();
    }

    private static ReviewFinding Disputed(string key, ReviewSeverity severity, string reply, ReviewReplyIntent intent) => new()
    {
        Id = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Key = key,
        Severity = severity,
        Confidence = 0.9,
        FilePath = "src/App.cs",
        LineStart = 12,
        Anchor = "the line",
        Title = "Title of " + key,
        Body = "The defect.",
        Status = ReviewFindingStatus.Disputed,
        RoundRaised = 1,
        CreatedAt = Now,
        UpdatedAt = Now,
        Events =
        [
            new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                Action = ReviewFindingAction.Dispute,
                ActorLogin = "author",
                Intent = intent,
                Text = reply + "\n\n(code host comment c-" + key + ")",
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = Now,
            },
        ],
    };
}
