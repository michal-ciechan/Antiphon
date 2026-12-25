using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #354: the reason recorded for a start-capable event handled after its PR closed.</summary>
[Category("Unit")]
public sealed class ReviewLateEventsTests
{
    private static readonly DateTimeOffset Sent = new(2026, 12, 20, 15, 59, 0, TimeSpan.Zero);

    [Test]
    public void The_reason_says_how_late_and_separates_merges_too_fast_to_review()
    {
        ReviewLateEvents.Reason(ReviewTriggerEvent.Opened, CodeHostPullRequestState.Merged, Sent, Sent.AddMinutes(20), Sent.AddMinutes(55))
            .ShouldBe("Merged before review: merged 20 min after the Opened event, handled 35 min after it merged, 55 min after the event; it would have started a review");
        ReviewLateEvents.Reason(ReviewTriggerEvent.ReadyForReview, CodeHostPullRequestState.Merged, Sent, Sent.AddSeconds(70), Sent.AddHours(3))
            .ShouldBe("Merged too fast to review: merged 1 min after the ReadyForReview event, handled 3 h after it merged, 3 h after the event; it would have started a review");
        ReviewLateEvents.Reason(ReviewTriggerEvent.Opened, CodeHostPullRequestState.Closed, null, null, Sent)
            .ShouldBe("Closed before review: the PR closed before this Opened event was handled; it would have started a review");
        ReviewLateEvents.StartCapable(ReviewTriggerEvent.Labeled).ShouldBeTrue();
        ReviewLateEvents.StartCapable(ReviewTriggerEvent.Synchronize).ShouldBeFalse();
        ReviewLateEvents.IsLate("Merged too fast to review: x").ShouldBeTrue();
        ReviewLateEvents.IsLate("Event does not start a review").ShouldBeFalse();
    }
}
