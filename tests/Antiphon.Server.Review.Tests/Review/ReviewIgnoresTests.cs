using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #344: a person ignoring a pull request in their review queue: keyed by the pull request (so new runs stay ignored), in force until
/// <c>Review:Queue:IgnoreUntil</c> says it changed (forever, push or gate; being assigned or named always counts under push and gate), the
/// <c>ignored:</c> and <c>ignores:</c> qualifiers, the sections' hide, show and only modes, and the personal digest leaving it out.
/// </summary>
[Category("Unit")]
public sealed class ReviewIgnoresTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Ignored = Now.AddHours(-2);

    [Test]
    public void C344_an_ignore_is_keyed_by_the_pull_request_and_snapshots_the_head_the_gate_and_whether_the_person_was_asked()
    {
        var gate = Gate(Ignored.AddHours(-1)) with { AssigneeLogin = "Ana", AddressedTo = ["bo"] };
        var first = Run(7, gate);
        var later = Run(7, null);
        ReviewIgnores.KeyOf(first.Subject).ShouldBe("github:acme/api#7");
        ReviewIgnores.KeyOf(later.Subject).ShouldBe(ReviewIgnores.KeyOf(first.Subject), "a new run of the same pull request has the same key");
        ReviewIgnores.KeyOf(first.Subject with { PrNumber = null }).ShouldBe($"subject:{first.Subject.Id:D}");

        var ignore = ReviewIgnores.Snapshot(first, "@Ana", " Ana A ", Ignored);
        (ignore.Login, ignore.DisplayName, ignore.HeadSha, ignore.GateId, ignore.WasAssigned, ignore.WasNamed)
            .ShouldBe(("ana", "Ana A", "h", gate.Id, true, false));
        ReviewIgnores.Snapshot(Run(7, gate, behind: "h2"), "bo", null, Ignored).ShouldSatisfyAllConditions(
            i => i.HeadSha.ShouldBe("h2", "the latest head the person saw"), i => i.WasNamed.ShouldBeTrue());
    }

    [Test]
    public void C344_gate_brings_it_back_when_a_gate_opens_later_or_the_person_is_assigned_or_named_and_forever_never()
    {
        var gate = Gate(Ignored.AddHours(-1));
        var ignore = ReviewIgnores.Snapshot(Run(7, gate), "ana", null, Ignored);
        const string mode = ReviewQueueSettings.Gate;

        ReviewIgnores.Back(ignore, Run(7, gate), mode).ShouldBeNull("the same gate");
        ReviewIgnores.Back(ignore, Run(7, null), mode).ShouldBeNull("no gate");
        ReviewIgnores.Back(ignore, Run(7, null, behind: "h9"), mode).ShouldBeNull("a push alone does not bring it back under gate");
        ReviewIgnores.Back(ignore, Run(7, Gate(Now.AddMinutes(-5))), mode).ShouldBe("a new gate opened");
        ReviewIgnores.Back(ignore, Run(7, gate with { AssigneeLogin = "ANA" }), mode).ShouldBe("you were assigned");
        ReviewIgnores.Back(ignore, Run(7, gate with { AddressedTo = ["ana"] }), mode).ShouldBe("you were named");
        ReviewIgnores.Back(ignore, Run(7, Gate(Now.AddMinutes(-5)) with { AssigneeLogin = "ana" }), ReviewQueueSettings.Forever).ShouldBeNull();

        var assigned = ReviewIgnores.Snapshot(Run(7, gate with { AssigneeLogin = "ana" }), "ana", null, Ignored);
        ReviewIgnores.Back(assigned, Run(7, gate with { AssigneeLogin = "ana" }), mode).ShouldBeNull("already assigned when they ignored it");

        ReviewIgnores.Back(ignore, Run(7, null, behind: "h9"), ReviewQueueSettings.Push).ShouldBe("new commits were pushed");
        ReviewIgnores.Back(ignore, Run(7, Gate(Now.AddMinutes(-5))), ReviewQueueSettings.Push).ShouldBeNull("a gate alone does not bring it back under push");
        ReviewIgnores.Back(ignore, Run(7, gate with { AssigneeLogin = "ana" }), ReviewQueueSettings.Push).ShouldBe("you were assigned");
    }

    [Test]
    public void C344_apply_lists_who_ignores_it_now_and_tells_only_the_viewer_why_their_ignore_came_back()
    {
        var gate = Gate(Ignored.AddHours(-1));
        var run = Run(7, Gate(Now.AddMinutes(-5)));
        var other = Run(8, gate);
        var ignores = new List<ReviewPrIgnore>
        {
            ReviewIgnores.Snapshot(Run(7, gate), "ana", "Ana", Ignored),
            ReviewIgnores.Snapshot(run, "bo", null, Now.AddMinutes(-1)),
            ReviewIgnores.Snapshot(run, "cy", null, Now.AddMinutes(-3)),
            ReviewIgnores.Snapshot(other, "ana", "Ana", Ignored),
        };

        ReviewIgnores.Apply([run, other], ignores, "Ana", ReviewQueueSettings.Gate);

        run.IgnoredBy.Select(i => i.Login).ShouldBe(["cy", "bo"], "oldest first; ana's ignore came back with the new gate");
        (run.IgnoreCount, run.IgnoredByMe, run.IgnoreBack).ShouldBe((2, false, "a new gate opened"));
        (other.IgnoreCount, other.IgnoredByMe, other.IgnoreBack).ShouldBe((1, true, null));

        ReviewIgnores.Apply([run], ignores, "bo", ReviewQueueSettings.Gate);
        (run.IgnoredByMe, run.IgnoreBack).ShouldBe((true, null), "another viewer is not told why ana's came back");
    }

    [Test]
    public void C344_ignored_and_ignores_qualifiers_match_the_viewer_a_login_and_the_count()
    {
        var mine = Run(1, null);
        var others = Run(2, null);
        var none = Run(3, null);
        ReviewIgnores.Apply([mine, others, none],
            [ReviewIgnores.Snapshot(mine, "lee", null, Ignored), ReviewIgnores.Snapshot(others, "ana", null, Ignored), ReviewIgnores.Snapshot(others, "bo", null, Ignored)],
            "lee", ReviewQueueSettings.Gate);
        var context = ReviewQueryContext.Empty(Now) with { ViewerLogin = "lee" };
        int[] Matching(string query) => new[] { mine, others, none }.Where(r => ReviewRunQuery.Parse(query).Matches(r, context))
            .Select(r => r.Subject.PrNumber!.Value).ToArray();

        Matching("ignored:me").ShouldBe([1]);
        Matching("-ignored:me").ShouldBe([2, 3]);
        Matching("ignored:@Ana").ShouldBe([2]);
        Matching("ignored:b*").ShouldBe([2]);
        Matching("ignores:>1").ShouldBe([2]);
        Matching("ignores:0").ShouldBe([3]);
        ReviewRunQuery.Qualifiers.ShouldContain("ignored");
        ReviewRunQuery.Qualifiers.ShouldContain("ignores");
    }

    [Test]
    public void C344_sections_hide_the_viewers_ignored_prs_by_default_show_or_list_only_them_and_count_them()
    {
        var mine = Run(1, null, waiting: ReviewWaitingOn.Humans);
        var open = Run(2, null, waiting: ReviewWaitingOn.Humans);
        ReviewIgnores.Apply([mine, open], [ReviewIgnores.Snapshot(mine, "lee", null, Ignored)], "lee", ReviewQueueSettings.Gate);
        IReadOnlyList<ReviewQueueSectionDto> sections = [new("anyone", "Waiting for anyone", null, "anyone", 40, false, false, false, "built-in")];
        ReviewRunGroupDto Anyone(string? mode, bool queryNamesIgnored = false) => ReviewRunSections.Group([mine, open], sections,
            mode is null ? new Dictionary<string, ReviewQueueSectionStateDto>() : new() { ["anyone"] = new ReviewQueueSectionStateDto(Ignored: mode) },
            "lee", [], queryNamesIgnored).Single();

        Anyone(null).ShouldSatisfyAllConditions(g => g.RunIds.ShouldBe([open.Id]), g => g.Ignored.ShouldBe(1), g => g.IgnoredMode.ShouldBe("hide"));
        Anyone("show").RunIds.ShouldBe([mine.Id, open.Id]);
        Anyone("only").RunIds.ShouldBe([mine.Id]);
        Anyone(null, queryNamesIgnored: true).RunIds.ShouldBe([mine.Id, open.Id], "a query naming ignored: decides which ignored PRs to list");
        ReviewRunSections.NamesIgnored("repo:x -ignored:me").ShouldBeTrue();
        ReviewRunSections.NamesIgnored("ignores:>1").ShouldBeFalse();
    }

    [Test]
    public void C344_the_personal_digest_leaves_out_what_its_person_ignores_and_the_setting_is_checked()
    {
        var waiting = Run(1, null, waiting: ReviewWaitingOn.Author, status: ReviewRunStatus.AwaitingFixes, updated: Now.AddDays(-1));
        var ignored = Run(2, null, waiting: ReviewWaitingOn.Author, status: ReviewRunStatus.AwaitingFixes, updated: Now.AddDays(-1));
        ReviewIgnores.Apply([waiting, ignored], [ReviewIgnores.Snapshot(ignored, "Dana", null, Ignored)], null, ReviewQueueSettings.Gate);
        var config = ReviewChasers.ForPersonal(new ReviewChasersSettings { Personal = new ReviewChaserSettings { MinWaitHours = 0 } });
        ReviewChasers.PersonalItems([waiting, ignored], "dana", config, Now, "https://antiphon.test").Select(i => i.PrNumber).ShouldBe([1]);

        var validator = new ReviewQueueSettingsValidator();
        validator.Validate(null, new ReviewQueueSettings()).Succeeded.ShouldBeTrue();
        validator.Validate(null, new ReviewQueueSettings { IgnoreUntil = "push" }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new ReviewQueueSettings { IgnoreUntil = "never" }).FailureMessage
            .ShouldBe("Review:Queue:IgnoreUntil 'never' is not forever, push, gate.");
        new ReviewQueueSettings().IgnoreMode.ShouldBe(ReviewQueueSettings.Gate);
        SettingKeys.IsLive("Review:Queue:IgnoreUntil").ShouldBeTrue();
    }

    private static ReviewOpenGateDto Gate(DateTime opened) => new(Guid.NewGuid(), ReviewGateKind.ApprovalGate, "human-approve", "Approval gate", null, opened);

    private static ReviewRunSummaryDto Run(int number, ReviewOpenGateDto? gate, string? behind = null, ReviewWaitingOn? waiting = null,
        ReviewRunStatus status = ReviewRunStatus.AtGate, DateTime? updated = null) => new()
    {
        Id = Guid.NewGuid(), Subject = ReviewRunQueryTests.Subject(number, "dana", "acme/api", $"PR {number}"), Status = status, Stage = ReviewStage.Review,
        Round = 1, BotOnlyRounds = 0, NeedsHumanApproval = null, OpenFindings = 0, OpenBlockers = 0, Models = [], CostUsd = 0, CostActualUsd = 0,
        CostEstimatedUsd = 0, BlastRadius = null, StartedAt = Now.AddHours(-3), UpdatedAt = updated ?? Now, WaitingOn = waiting, OpenGate = gate,
        BehindHeadSha = behind,
    };
}
