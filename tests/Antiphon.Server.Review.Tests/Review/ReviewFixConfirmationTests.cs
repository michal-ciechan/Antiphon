using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #320: a finding's latest fix-check verdict across fix-verify nodes, manual fix checks and reconcile reports, and a person's
/// one-click answer to an unconfirmed one (Confirm fixed is settled, not a claim; it resolves the thread).
/// </summary>
[Category("Unit")]
public sealed class ReviewFixConfirmationTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public void The_latest_check_wins_by_time_not_iteration_and_an_untouched_verdict_never_hides_a_judged_one()
    {
        var round = Execution("fix-verify", iteration: 2, T0, Report("aaa", Verdict("F1", FixVerifyVerdicts.NotFixed, 0.9), Verdict("F2", FixVerifyVerdicts.Fixed, 0.95)));
        var manual = Execution(ReviewNodeExecution.ManualFixCheck, iteration: 0, T0.AddHours(1),
            Report("bbb", Verdict("F1", FixVerifyVerdicts.Unverified, 0.65, FixVerifyVerdicts.Fixed), Verdict("F2", FixVerifyVerdicts.Untouched, null)));
        var reconcile = Execution(ReviewService.ReconcileNode, iteration: 2, T0.AddMinutes(30),
            ReviewWalk.ToJson(new ReviewFinishReport("Reconciled", "aaa", "ccc", true, [], 0) { FixCheck = ReportOf("ccc", Verdict("F3", FixVerifyVerdicts.Partly, 0.85)) }));

        var latest = ReviewFixConfirmation.Latest([manual, reconcile, round]);

        latest["F1"].Verdict.Verdict.ShouldBe(FixVerifyVerdicts.Unverified);
        latest["F1"].Head.ShouldBe("bbb");
        latest["F2"].Verdict.Verdict.ShouldBe(FixVerifyVerdicts.Fixed);
        latest["F3"].Verdict.Verdict.ShouldBe(FixVerifyVerdicts.Partly);
        latest["F3"].Head.ShouldBe("ccc");
    }

    [Test]
    public void Only_an_unverified_verdict_with_a_probability_on_an_answerable_finding_offers_the_answer()
    {
        var unconfirmed = Latest(Verdict("F1", FixVerifyVerdicts.Unverified, 0.65, FixVerifyVerdicts.Fixed));
        var dto = ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Open), unconfirmed, 0.8).ShouldNotBeNull();
        dto.CanDecide.ShouldBeTrue();
        dto.Leaning.ShouldBe(FixVerifyVerdicts.Fixed);
        dto.Threshold.ShouldBe(0.8);
        dto.Decision.ShouldBeNull();

        ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Open), Latest(Verdict("F1", FixVerifyVerdicts.Unverified, null)), 0.8)!.CanDecide.ShouldBeFalse();
        ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Open), Latest(Verdict("F1", FixVerifyVerdicts.NotFixed, 0.9)), 0.8)!.CanDecide.ShouldBeFalse();
        ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Dismissed), unconfirmed, 0.8)!.CanDecide.ShouldBeFalse();
        ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Accepted), unconfirmed, 0.8)!.CanDecide.ShouldBeTrue();
        ReviewFixConfirmation.Dto(Finding(ReviewFindingStatus.Open), null, 0.8).ShouldBeNull();
    }

    [Test]
    public void Confirm_fixed_is_settled_resolves_the_thread_and_is_recorded_as_the_decision()
    {
        var finding = Finding(ReviewFindingStatus.Fixed);
        var confirmed = Event(finding, ReviewFindingAction.Fixed, $"{ReviewFixConfirmation.ConfirmedPrefix}The fix check at `bbb` said looks addressed.",
            T0.AddHours(2));

        ReviewFixConfirmation.IsConfirmation(confirmed).ShouldBeTrue();
        ReviewRoundsPolicy.IsClaimedFixed(finding).ShouldBeFalse();
        ReviewFindingSync.Resolves(confirmed, trustAuthor: false).ShouldBeTrue();
        ReviewFindingSync.ReplyText(confirmed).ShouldBe("Lee confirmed this is fixed.\n\nThe fix check at `bbb` said looks addressed.");
        var dto = ReviewFixConfirmation.Dto(finding, Latest(Verdict("F1", FixVerifyVerdicts.Unverified, 0.65, FixVerifyVerdicts.Fixed)), 0.8)!;
        dto.Decision.ShouldBe(ReviewFixConfirmation.Fixed);
        dto.DecidedBy.ShouldBe("Lee");
        dto.CanDecide.ShouldBeFalse();

        // A plain Fixed by a person stays a claim the next check verifies, and leaves the thread open.
        var claimed = Finding(ReviewFindingStatus.Fixed);
        var claim = Event(claimed, ReviewFindingAction.Fixed, "Done.", T0.AddHours(2));
        ReviewRoundsPolicy.IsClaimedFixed(claimed).ShouldBeTrue();
        ReviewFindingSync.Resolves(claim, trustAuthor: false).ShouldBeFalse();
    }

    [Test]
    public void Still_present_is_recorded_as_the_decision_and_an_answer_before_the_verdict_does_not_count()
    {
        var finding = Finding(ReviewFindingStatus.Open);
        Event(finding, ReviewFindingAction.Reply, $"{ReviewFixConfirmation.StillPresentPrefix}An older answer.", T0);
        var latest = Latest(Verdict("F1", FixVerifyVerdicts.Unverified, 0.65, FixVerifyVerdicts.Fixed));
        ReviewFixConfirmation.Dto(finding, latest, 0.8)!.Decision.ShouldBeNull();

        Event(finding, ReviewFindingAction.Reply, $"{ReviewFixConfirmation.StillPresentPrefix}The fix check at `bbb` said looks addressed.", T0.AddHours(2));
        var dto = ReviewFixConfirmation.Dto(finding, latest, 0.8)!;
        dto.Decision.ShouldBe(ReviewFixConfirmation.Present);
        dto.CanDecide.ShouldBeFalse();
    }

    [Test]
    public void Said_names_the_leaning_the_probability_against_the_bar_and_the_citation()
    {
        ReviewFixConfirmation.Said(Verdict("F1", FixVerifyVerdicts.Unverified, 0.65, FixVerifyVerdicts.Fixed) with { Citation = "src/A.cs:42" }, 0.8)
            .ShouldBe("looks addressed (p=0.65, below the 0.80 bar) at `src/A.cs:42`");
        ReviewFixConfirmation.Said(Verdict("F1", FixVerifyVerdicts.Unverified, 0.45, FixVerifyVerdicts.Partly), 0.8)
            .ShouldBe("possibly partly fixed (p=0.45, below the 0.80 bar)");
    }

    private static FixVerdict Verdict(string key, string verdict, double? confidence, string? leaning = null) =>
        new(key, verdict, confidence, null, null, false, null, null, null, null) { Leaning = leaning };

    private static FixVerifyReport ReportOf(string head, params FixVerdict[] verdicts) => new("diff", null, "base", head, verdicts);

    private static string Report(string head, params FixVerdict[] verdicts) => ReviewWalk.ToJson(ReportOf(head, verdicts));

    private static ReviewNodeExecution Execution(string nodeId, int iteration, DateTime at, string output) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Status = ReviewNodeStatus.Succeeded, StartedAt = at, CompletedAt = at, OutputJson = output,
    };

    private static ReviewLatestFixVerdict Latest(FixVerdict verdict) => new(verdict, "bbb", T0.AddHours(1));

    private static ReviewFinding Finding(ReviewFindingStatus status) => new()
    {
        Id = Guid.NewGuid(), Key = "F1", Status = status, FilePath = "src/A.cs", Anchor = "x", Title = "t", Body = "b", Severity = ReviewSeverity.Minor,
        Flags = [], CreatedAt = T0, UpdatedAt = T0,
    };

    private static ReviewFindingEvent Event(ReviewFinding finding, ReviewFindingAction action, string text, DateTime at)
    {
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = action, ActorLogin = "lee", ActorDisplayName = "Lee", Text = text,
            SyncState = ReviewSyncState.Pending, CreatedAt = at,
        };
        finding.Events.Add(evt);
        return evt;
    }
}
