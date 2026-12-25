using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>The rule changes page: what it derives from a learn proposal, its signals and the finding counts.</summary>
[Category("Unit")]
public sealed class ReviewRuleChangesTests
{
    private static readonly DateTime Today = new(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_change_needs_a_person_only_when_nothing_else_moves_it_on()
    {
        static bool Needs(string status, bool tested = true, Guid? gate = null, int? pr = 7, string? problem = null) =>
            ReviewRuleChanges.NeedsPerson(new ReviewLearnProposal { Status = status, GateId = gate, PullRequestNumber = pr, Problem = problem }, tested);

        Needs(ReviewLearnStatuses.Gated).ShouldBeTrue();
        Needs(ReviewLearnStatuses.Refused).ShouldBeTrue();
        Needs(ReviewLearnStatuses.Evaluating).ShouldBeFalse();
        Needs(ReviewLearnStatuses.Merged).ShouldBeFalse();
        Needs(ReviewLearnStatuses.Passed).ShouldBeFalse("it waits for the others in its pull request");
        Needs(ReviewLearnStatuses.Passed, gate: Guid.NewGuid()).ShouldBeTrue("auto-merge is off");
        Needs(ReviewLearnStatuses.Passed, pr: null).ShouldBeTrue("nothing opens its pull request");
        Needs(ReviewLearnStatuses.Approved).ShouldBeFalse();
        Needs(ReviewLearnStatuses.Approved, problem: "The pull request was not merged").ShouldBeTrue();
        Needs(ReviewLearnStatuses.AwaitingEval).ShouldBeFalse();
        Needs(ReviewLearnStatuses.AwaitingEval, tested: false).ShouldBeTrue("without the A/B only a person merges it");
    }

    [Test]
    public void The_replay_counts_false_alarms_and_lost_problems_from_the_ab()
    {
        static ReviewLearnEvalVariantRow Variant(int failures, int? mustFind) => new("v", "e", 1, 2, 1, failures, 4, 0, null, 0, 0, mustFind);
        var outcome = new ReviewLearnEvalOutcome("gate", [], [Variant(3, 5), Variant(2, 5)],
        [
            new("new-1", true, "scored", false, "scored", true, [], ["must not post x", "must not post y"], []),
            new("golden", false, "scored", true, "scored", false, ["must find a", "must not post z", "direction of b"], [], []),
        ], []);

        ReviewRuleChanges.Replay(outcome).ShouldBe(new ReviewRuleReplayDto(3, 2, 1, 5, 1, 1, 1));
        ReviewRuleChanges.Replay(outcome with { Variants = [Variant(3, null), Variant(2, null)] })!.Real.ShouldBeNull("an A/B from before the total was kept");
        ReviewRuleChanges.Replay(null).ShouldBeNull();
    }

    [Test]
    public void Each_person_and_finding_is_one_dispute_with_their_words_and_who_was_right()
    {
        ReviewRuleChangeDisputeRow Row(string key, string login, int hour, ReviewFindingStatus? status, string? text = null, string? instruction = null) => new()
        {
            SignalId = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7, FindingKey = key, Login = login, FindingStatus = status, Text = text,
            Instruction = instruction, CreatedAt = Today.AddHours(hour),
        };

        var disputes = ReviewRuleChanges.Disputes([
            Row("F1", "dana", 1, ReviewFindingStatus.Dismissed, "It is locked by the caller."),
            Row("F1", "Dana", 2, ReviewFindingStatus.Dismissed),
            Row("F2", "erin", 3, ReviewFindingStatus.Fixed, instruction: new string('x', 500)),
            Row("F3", "erin", 4, ReviewFindingStatus.Disputed),
        ]);

        disputes.Select(d => (d.FindingKey, d.Login, d.Won)).ShouldBe([("F3", "erin", null), ("F2", "erin", "antiphon"), ("F1", "dana", "person")]);
        disputes[2].Said.ShouldBe("It is locked by the caller.", "a later reaction without words does not hide the reply");
        disputes[1].Said!.Length.ShouldBe(ReviewRuleChanges.MaxSaid + 1);
    }

    [Test]
    public void Findings_count_where_the_change_applies_and_every_week_is_there()
    {
        static ReviewCheckDayRow Day(string repo, int ago, int raised, int dismissed) =>
            new() { CheckId = "SEED-1", Repo = repo, Day = Today.AddDays(-ago), Raised = raised, Dismissed = dismissed };
        ReviewCheckDayRow[] rows = [Day("acme/widgets", 0, 3, 1), Day("ACME/widgets", 83, 2, 2), Day("acme/widgets", 84, 9, 9), Day("acme/other", 7, 5, 0)];
        var byCheck = rows.ToLookup(r => r.CheckId.ToLowerInvariant());

        var repo = new ReviewLearnProposal { CheckId = "seed-1", Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = "repo" };
        ReviewRuleChanges.RowsOf(repo, byCheck).Sum(r => r.Raised).ShouldBe(14);
        ReviewRuleChanges.RowsOf(new ReviewLearnProposal { CheckId = "SEED-1", Repo = "acme/widgets", LayerKind = "org" }, byCheck).Count.ShouldBe(4);
        ReviewRuleChanges.RowsOf(new ReviewLearnProposal { Repo = "acme/widgets", LayerKind = "org" }, byCheck).ShouldBeEmpty("a new check");

        var weeks = ReviewRuleChanges.ByWeek(rows, Today);
        weeks.Count.ShouldBe(ReviewRuleChanges.Weeks);
        weeks[0].ShouldBe(new ReviewRuleWeekDto(Today.AddDays(-83), 2, 2));
        weeks[^2].ShouldBe(new ReviewRuleWeekDto(Today.AddDays(-13), 5, 0));
        weeks[^1].ShouldBe(new ReviewRuleWeekDto(Today.AddDays(-6), 3, 1));
        weeks.Count(w => w.Raised == 0).ShouldBe(9);
    }
}
