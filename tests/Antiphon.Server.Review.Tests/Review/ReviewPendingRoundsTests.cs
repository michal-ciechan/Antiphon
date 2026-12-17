using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #308: the debounced round kept on the run: a push of a new head moves it, the same head leaves it alone, the maximum wait caps
/// it, a round that starts clears it, and how it is worded (the GitHub status, the time left) and searched (<c>pending:true</c>).
/// </summary>
[Category("Unit")]
public sealed class ReviewPendingRoundsTests
{
    private static readonly DateTime T0 = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string Reviewed = new('a', 40);
    private static readonly string First = new('b', 40);
    private static readonly string Second = new('c', 40);

    private static ReviewRun Run() => new()
    {
        Id = Guid.NewGuid(), Status = ReviewRunStatus.AwaitingFixes,
        Subject = new ReviewSubject { HeadSha = Reviewed },
    };

    [Test]
    public void C308_a_new_head_moves_the_round_and_the_same_head_leaves_it_alone()
    {
        var run = Run();
        ReviewPendingRounds.Hold(run, First, T0, "dana", 14400, null).ShouldBe(T0.AddHours(4));
        (run.PendingRoundHead, run.PendingRoundPushes, run.PendingRoundFirstPushAt, run.PendingRoundLastPushBy, run.PendingRoundMaxDueAt)
            .ShouldBe((First, 1, (DateTime?)T0, "dana", (DateTime?)null));

        // A redelivered event, a polling pass or a restart reads the same head: the time stays.
        ReviewPendingRounds.Hold(run, First.ToUpperInvariant(), T0.AddHours(2), null, 14400, null).ShouldBe(T0.AddHours(4));
        run.PendingRoundPushes.ShouldBe(1);
        run.PendingRoundLastPushBy.ShouldBe("dana");

        ReviewPendingRounds.Hold(run, Second, T0.AddHours(1), "erin", 14400, null).ShouldBe(T0.AddHours(5));
        (run.PendingRoundHead, run.PendingRoundPushes, run.PendingRoundFirstPushAt, run.PendingRoundLastPushAt, run.PendingRoundLastPushBy)
            .ShouldBe((Second, 2, (DateTime?)T0, (DateTime?)T0.AddHours(1), "erin"));

        var dto = ReviewPendingRounds.Dto(run, paused: false).ShouldNotBeNull();
        dto.ShouldBe(new ReviewPendingRoundDto(Second, Reviewed, T0.AddHours(5), null, 14400, 2, T0.AddHours(1), "erin", false));

        ReviewPendingRounds.Clear(run);
        (run.PendingRoundHead, run.PendingRoundDueAt, run.PendingRoundPushes, run.PendingRoundFirstPushAt).ShouldBe((null, null, 0, null));
        ReviewPendingRounds.Dto(run, paused: false).ShouldBeNull();

        // After a round, the next push counts from itself again.
        ReviewPendingRounds.Hold(run, First, T0.AddHours(9), null, 60, null).ShouldBe(T0.AddHours(9).AddMinutes(1));
        (run.PendingRoundPushes, run.PendingRoundFirstPushAt).ShouldBe((1, (DateTime?)T0.AddHours(9)));
    }

    [Test]
    public void C308_the_maximum_wait_starts_the_round_however_often_pushes_come()
    {
        var run = Run();
        // A 4-hour debounce, an 8-hour maximum, a push every hour: the round starts 8 hours after the first unreviewed push.
        for (var hour = 0; hour < 8; hour++)
        {
            var due = ReviewPendingRounds.Hold(run, $"{hour:x}".PadLeft(40, 'd'), T0.AddHours(hour), null, 14400, 28800);
            due.ShouldBe(hour < 4 ? T0.AddHours(hour + 4) : T0.AddHours(8), $"push at hour {hour}");
            run.PendingRoundMaxDueAt.ShouldBe(T0.AddHours(8));
        }
        run.PendingRoundPushes.ShouldBe(8);
        // A push after the maximum is already due: the caller starts the round at once.
        ReviewPendingRounds.Hold(run, Second, T0.AddHours(8).AddMinutes(1), null, 14400, 28800).ShouldBe(T0.AddHours(8));

        // No maximum (null or 0) leaves the debounce alone.
        var open = Run();
        ReviewPendingRounds.Hold(open, First, T0, null, 14400, 0).ShouldBe(T0.AddHours(4));
        open.PendingRoundMaxDueAt.ShouldBeNull();
    }

    /// <summary>GitHub #308 (follow-up): a hold on the head the run already took (recorded from a late event) shows nothing.</summary>
    [Test]
    public void C308_a_hold_on_the_head_the_run_already_took_shows_no_pending_round()
    {
        var run = Run();
        ReviewPendingRounds.Reviewed(run, Reviewed.ToUpperInvariant()).ShouldBeTrue();
        ReviewPendingRounds.Reviewed(run, First).ShouldBeFalse();
        ReviewPendingRounds.Hold(run, Reviewed, T0, null, 14400, null);
        ReviewPendingRounds.Dto(run, paused: false).ShouldBeNull();
        ReviewPendingRounds.Hold(run, First, T0.AddMinutes(1), null, 14400, null);
        ReviewPendingRounds.Dto(run, paused: false).ShouldNotBeNull().LatestHead.ShouldBe(First);
    }

    [Test]
    public void C308_a_finished_run_shows_no_pending_round_and_a_paused_one_says_so()
    {
        var run = Run();
        ReviewPendingRounds.Hold(run, First, T0, null, 120, null);
        ReviewPendingRounds.Dto(run, paused: true).ShouldNotBeNull().Paused.ShouldBeTrue();
        run.Status = ReviewRunStatus.Merged;
        ReviewPendingRounds.Dto(run, paused: false).ShouldBeNull();
    }

    [Test]
    public void C308_the_status_names_the_time_the_round_starts()
    {
        ReviewPendingRounds.Remaining(TimeSpan.FromSeconds(30)).ShouldBe("under a minute");
        ReviewPendingRounds.Remaining(TimeSpan.FromMinutes(45)).ShouldBe("45m");
        ReviewPendingRounds.Remaining(TimeSpan.FromMinutes(192)).ShouldBe("3h 12m");
        ReviewPendingRounds.Remaining(TimeSpan.FromHours(4)).ShouldBe("4h");
        ReviewPendingRounds.Remaining(TimeSpan.FromHours(51)).ShouldBe("2d 3h");
        ReviewPendingRounds.Remaining(TimeSpan.FromHours(48)).ShouldBe("2d");

        var now = T0.AddHours(3);
        ReviewService.RoundComingDescription(TimeSpan.FromMinutes(192), now.AddMinutes(192), now)
            .ShouldBe("New commits; the next review round starts at 15:12 UTC (in 3h 12m)");
        ReviewService.RoundComingDescription(TimeSpan.FromHours(20), now.AddHours(20), now)
            .ShouldBe("New commits; the next review round starts at 17 Dec 08:00 UTC (in 20h)");
        ReviewService.RoundComingDescription(TimeSpan.FromSeconds(30), now.AddSeconds(30), now)
            .ShouldBe("New commits; the next review round starts in under a minute");
        // Without the run's due time (an older hold), the text is as before.
        ReviewService.RoundComingDescription(TimeSpan.FromMinutes(2)).ShouldBe("New commits; the next review round starts in about 2 minutes");
        ReviewService.RoundComingDescription(null).ShouldBe("New commits; the next review round is starting");
        ReviewService.RoundComingDescription(TimeSpan.FromHours(20), now.AddHours(20), now).Length.ShouldBeLessThanOrEqualTo(140);
    }

    [Test]
    public void C308_pending_filters_runs_waiting_for_a_debounced_round()
    {
        var at = new DateTimeOffset(T0);
        var waiting = new ReviewRunSummaryDto
        {
            Id = Guid.NewGuid(), Subject = ReviewRunQueryTests.Subject(1, "dana", "acme/api", "t"), Status = ReviewRunStatus.AwaitingFixes,
            Stage = ReviewStage.Review, Round = 1, BotOnlyRounds = 0, NeedsHumanApproval = null, OpenFindings = 0, OpenBlockers = 0, OpenMajors = 0,
            OpenNits = 0, Models = [], CostUsd = 0, CostActualUsd = 0, CostEstimatedUsd = 0, BlastRadius = null, StartedAt = T0.AddHours(-1),
            UpdatedAt = T0, WaitingOn = null, OpenGate = null,
            PendingRound = new ReviewPendingRoundDto(First, Reviewed, T0.AddHours(4), null, 14400, 1, T0, "dana", false),
        };
        var idle = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(2, "dana", "acme/api", "u"), ReviewRunStatus.AwaitingFixes);
        var context = ReviewQueryContext.Empty(at.UtcDateTime);
        ReviewRunQuery.Parse("pending:true").Matches(waiting, context).ShouldBeTrue();
        ReviewRunQuery.Parse("pending:true").Matches(idle, context).ShouldBeFalse();
        ReviewRunQuery.Parse("-pending:true").Matches(waiting, context).ShouldBeFalse();
        ReviewRunQuery.Qualifiers.ShouldContain("pending");
    }
}
