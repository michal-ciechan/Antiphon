using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #298: the review stats' rules: a team's numbers over a week (volume, speed, quality, cost, hot spots, people) from the #276 cost
/// report's runs and the gates, findings and run times, the person's own part, an empty period, the digest's message with the change from
/// the previous period, and the digests' typed schedules over the org and team layers.
/// </summary>
[Category("Unit")]
public sealed class ReviewStatsTests
{
    private const string Team = "acme/payments";
    private const string Base = "https://antiphon.test";

    /// <summary>The week: Monday 7 December 09:00 to Monday 14 December 09:00 (UTC); the previous week before it.</summary>
    private static readonly DateTime Since = At(7, 9);
    private static readonly DateTime Until = At(14, 9);
    private static readonly DateTime PreviousSince = Since.AddDays(-7);

    private static DateTime At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);

    private static readonly Guid A = Id(1), B = Id(2), C = Id(3), D = Id(4), P = Id(5), Z = Id(6), X = Id(7);

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static ReviewCostReport.Run Run(Guid id, string repo, int pr, string author, DateTime started, int rounds, decimal cost) =>
        new(new ReviewCostRunDto(id, repo, pr, $"PR {pr}", author, false, Team, started, rounds, cost),
            Enumerable.Range(1, rounds).Select(i => new ReviewCostRoundDto(i, i, i == 1 ? "opened" : "push", i == 1 ? "other" : "push",
                started.AddMinutes(i), null, 0, 0, 0, false, false, false)).ToList());

    // The team's PRs of the week: dana's two on acme/api, sam's two on acme/web; and dana's one of the week before.
    private static readonly IReadOnlyList<ReviewCostReport.Run> Week =
    [
        Run(A, "acme/api", 1, "dana", At(8, 10), 1, 1.00m),
        Run(B, "acme/api", 2, "dana", At(9, 10), 3, 3.00m),
        Run(C, "acme/web", 3, "sam", At(10, 10), 4, 2.00m),
        Run(D, "acme/web", 4, "sam", At(11, 10), 3, 0m),
    ];

    private static readonly IReadOnlyList<ReviewCostReport.Run> WeekBefore = [Run(P, "acme/api", 0, "dana", At(1, 10), 2, 4.00m)];

    private static ReviewStatsGateRow Gate(Guid run, string author, ReviewGateKind kind, string? teamKey, DateTime opened, DateTime? decided,
        ReviewGateDecision? decision, string? by, string repo = "acme/web", int pr = 3, string owner = Team) =>
        new(Guid.NewGuid(), run, repo, pr, $"PR {pr}", author, [owner], kind, teamKey, null, opened, decided, decision, by);

    private static readonly ReviewStatsData Data = new(
        [
            new ReviewStatsRunRow(A, At(8, 10, 30), At(8, 11, 30), 2),
            new ReviewStatsRunRow(B, At(9, 12), null, 0),
            new ReviewStatsRunRow(C, At(10, 11), null, 1),
            new ReviewStatsRunRow(D, null, null, 0),
            new ReviewStatsRunRow(P, At(1, 10, 30), null, 0),
        ],
        [
            new ReviewStatsFindingRow(A, ReviewSeverity.Major, ReviewFindingStatus.Fixed, "sql", false),
            new ReviewStatsFindingRow(A, ReviewSeverity.Minor, ReviewFindingStatus.Dismissed, "naming", false),
            new ReviewStatsFindingRow(B, ReviewSeverity.Minor, ReviewFindingStatus.Dismissed, "naming", false),
            new ReviewStatsFindingRow(B, ReviewSeverity.Nit, ReviewFindingStatus.Dismissed, "naming", false),
            new ReviewStatsFindingRow(B, ReviewSeverity.Blocker, ReviewFindingStatus.Deferred, "sql", false),
            new ReviewStatsFindingRow(B, ReviewSeverity.Minor, ReviewFindingStatus.Open, "external:lee", true),
            new ReviewStatsFindingRow(C, ReviewSeverity.Major, ReviewFindingStatus.Disputed, "naming", false),
        ],
        [
            // lee approves dana's B after two working hours: B is approved by a person.
            Gate(B, "dana", ReviewGateKind.ApprovalGate, Team, At(9, 13), At(9, 15), ReviewGateDecision.Approve, "lee", "acme/api", 2),
            // kim sends sam's C for another round after six working hours; C's approval gate then waits past the week's end.
            Gate(C, "sam", ReviewGateKind.ReviewGate, null, At(10, 10), At(10, 16), ReviewGateDecision.AnotherRound, "kim"),
            Gate(C, "sam", ReviewGateKind.ApprovalGate, Team, At(10, 10), null, null, null),
            // Not the team's: another team's gate dana decided, an excluded author's waiting gate, a learn proposal.
            Gate(Z, "zed", ReviewGateKind.ReviewGate, "acme/other", At(8, 9), At(8, 10, 30), ReviewGateDecision.Approve, "dana", "acme/other", 9, "acme/other"),
            Gate(X, "svc-dependency-bot", ReviewGateKind.ApprovalGate, Team, At(8, 9), null, null, null, "acme/web", 8),
            Gate(D, "sam", ReviewGateKind.LearnProposal, Team, At(11, 9), null, null, null, "acme/web", 4),
        ]);

    private static readonly string[] Exclude = ["svc-*"];

    private static ReviewStatsNumbersDto TeamNumbers(IReadOnlyList<ReviewCostReport.Run> runs, DateTime since, DateTime until) =>
        ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.TeamKind, Team, 8, 10m, Exclude), runs, Data, since, until);

    [Test]
    public void A_team_week_counts_volume_speed_quality_cost_hot_spots_and_people_from_its_runs_and_gates()
    {
        var week = TeamNumbers(Week, Since, Until);

        week.Volume.ShouldBe(new ReviewStatsVolumeDto(4, 11, 3, 4, 2, 1, 1, 0.5));

        var speed = week.Speed;
        (speed.FirstReviewHoursMedian, speed.FirstReviewHoursP90, speed.ApprovalHoursMedian, speed.ApprovalHoursP90).ShouldBe((1.0, 2.0, 2.0, 3.0),
            "first review 0.5, 2 and 1 hours; approval 1 hour after A's first review (the bot) and 3 after B's (lee)");
        (speed.GatesDecided, speed.GateWaitWorkingHoursMedian).ShouldBe((2, 4.0), "lee's 2 and kim's 6 working hours; dana's gate is another team's");
        (speed.SlaWorkingHours, speed.SlaBreaches, speed.WaitingAtEnd).ShouldBe((8.0, 1, 1),
            "C's approval gate waited Thursday 10:00 to Monday 09:00: 15 working hours; the excluded author's gate is not counted");
        speed.Waiting.ShouldBe([new ReviewStatsWaitingDto(C, "acme/web", 3, "PR 3", "approval", 15, null)]);

        var quality = week.Quality;
        quality.Findings.ShouldBe(6, "the imported thread is not Antiphon's finding");
        quality.BySeverity.ShouldBe([new("blocker", 1), new("major", 2), new("minor", 2), new("nit", 1)]);
        (quality.Fixed, quality.Deferred, quality.Dismissed, quality.Disputed).ShouldBe((1, 1, 3, 1));
        (quality.FixedShare, quality.DismissedShare).ShouldBe((0.167, 0.5));
        (quality.MissedByAntiphon, quality.VerifierDrops).ShouldBe((1, 3));

        var cost = week.Cost;
        (cost.CostUsd, cost.CostPerPr, cost.CostPerRound, cost.CapUsd, cost.CapShare).ShouldBe((6.00m, 1.5m, 0.545455m, 10m, 0.6));
        cost.CostUsd.ShouldBe(ReviewCostReport.Row(ReviewCostReport.TotalKey, Week, withRuns: false).CostUsd, "the cost report's total");
        cost.TopPrs.Select(p => (p.RunId, p.CostUsd)).ShouldBe([(B, 3.00m), (C, 2.00m), (A, 1.00m)], "D cost nothing");

        week.Hotspots.Repos.ShouldBe([new("acme/api", 5), new("acme/web", 1)]);
        week.Hotspots.Checks.ShouldBe([new("naming", 4), new("sql", 2)]);
        week.Hotspots.OftenDismissed.ShouldBe([new ReviewStatsCheckDto("naming", 4, 3, 0.75)]);

        week.People.TopApprovers.ShouldBe([new ReviewStatsPersonDto("lee", 1, 2)]);
        week.People.GatePickUps.ShouldBe([new ReviewStatsPersonDto("kim", 1, 6), new ReviewStatsPersonDto("lee", 1, 2)]);
        week.People.ManyRounds.ShouldBe([new ReviewStatsAuthorRoundsDto("sam", 2, 3.5)], "dana's median is 2");
        week.Handled.ShouldBeNull();
        week.Empty.ShouldBeFalse();
    }

    [Test]
    public void A_person_gets_their_own_PRs_the_gates_they_decided_and_their_team_medians_and_an_empty_period_is_empty()
    {
        var mine = Week.Where(r => r.Dto.Author == "dana").ToList();
        var dana = ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.PersonalKind, "dana", 8, null, Exclude, Week, Team), mine, Data, Since, Until);

        (dana.Volume.PullRequests, dana.Volume.Rounds, dana.Volume.RoundsPerPrMedian, dana.Cost.CostUsd, dana.Cost.CostPerPr).ShouldBe((2, 4, 2.0, 4.00m, 2.00m));
        (dana.Quality.Findings, dana.Quality.Fixed).ShouldBe((5, 1), "the findings on dana's PRs");
        (dana.Speed.GatesDecided, dana.Speed.ApprovalHoursMedian).ShouldBe((1, 2.0), "lee's gate on dana's B; her PRs waited 1 and 3 hours for approval");
        dana.Handled.ShouldBe(new ReviewStatsHandledDto(1, 1, 1.5, Team, 3, 1.5m), "dana decided another team's gate; her team's PRs had 1, 3, 4 and 3 rounds");

        var idle = ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.TeamKind, "acme/idle", 8, null, []), [], Data, Since, Until);
        idle.Empty.ShouldBeTrue("no PR, no gate decided, none waiting");
        ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.TeamKind, Team, 8, null, []), [], Data, Since, Until).Empty
            .ShouldBeFalse("with no PR of its own the team still has gates decided and waiting");
    }

    [Test]
    public void A_gate_closed_with_no_decision_is_not_a_human_gate_decided()
    {
        // A push supersedes dana's approval gate an hour after it opened; a run close and a settled dispute close two more with no decision.
        var undecided = new ReviewStatsData([], [],
        [
            Gate(A, "dana", ReviewGateKind.ApprovalGate, Team, At(8, 10), At(8, 11), null, null, "acme/api", 1),
            Gate(B, "dana", ReviewGateKind.ReviewGate, Team, At(8, 10), At(10, 16), null, null, "acme/api", 2),
            Gate(C, "sam", ReviewGateKind.ApprovalGate, Team, At(9, 10), At(11, 16), null, null),
        ]);
        var scope = new ReviewStats.Scope(ReviewStats.TeamKind, Team, 8, null, []);
        var numbers = ReviewStats.Numbers(scope, [], undecided, Since, Until);

        (numbers.Speed.GatesDecided, numbers.Speed.GateWaitWorkingHoursMedian, numbers.Speed.SlaBreaches, numbers.Speed.WaitingAtEnd)
            .ShouldBe((0, (double?)null, 0, 0), "a superseded or closed gate was not decided by a person, and it is no longer waiting");
        numbers.People.GatePickUps.ShouldBeEmpty();
        numbers.Empty.ShouldBeTrue("a gate closed with no decision is nothing to report");

        var mixed = undecided with
        {
            Gates = [.. undecided.Gates, Gate(D, "sam", ReviewGateKind.ApprovalGate, Team, At(11, 10), At(11, 12), ReviewGateDecision.Approve, "lee", "acme/web", 4)],
        };
        var withOne = ReviewStats.Numbers(scope, [], mixed, Since, Until);
        (withOne.Speed.GatesDecided, withOne.Speed.GateWaitWorkingHoursMedian, withOne.Speed.SlaBreaches).ShouldBe((1, (double?)2.0, 0),
            "only lee's decision counts: its two working hours, and no breach from the gates closed with none");
    }

    [Test]
    public void C2556_zero_cap_shows_spend_without_a_percentage_and_an_unset_cap_is_absent()
    {
        string Message(decimal? cap, IReadOnlyList<ReviewCostReport.Run> runs)
        {
            var current = ReviewStats.Numbers(new(ReviewStats.TeamKind, Team, 8, cap, []), runs, Data, Since, Until);
            current.Cost.CapUsd.ShouldBe(cap);
            current.Cost.CapShare.ShouldBeNull();
            return ReviewStats.Render(new(ReviewStats.TeamKind, Team, current, TeamNumbers([], PreviousSince, Since), "", false),
                ReviewStats.Daily, [ReviewStats.Cost], false);
        }

        Message(null, Week).ShouldNotContain("cap");
        Message(0, Week).ShouldEndWith("$6.00 spent against the $0.00 cap");
        Message(0, [Week[3]]).ShouldEndWith("$0.00 spent against the $0.00 cap");
    }

    [Test]
    public void C2556_only_imported_human_threads_are_misses_and_a_linked_finding_remains_ours()
    {
        ReviewStatsFindingRow Imported(string? check) => new(A, ReviewSeverity.Minor, ReviewFindingStatus.Open, check, true);
        var data = Data with
        {
            Findings = [Imported("external:lee"), Imported("external:ci[Bot]"), Imported("external:system:sync"),
                Imported("external:"), Imported(null), Imported("other"), Imported("sql") with { External = false }],
        };
        var quality = ReviewStats.Numbers(new(ReviewStats.TeamKind, Team, 8, null, []), Week, data, Since, Until).Quality;
        (quality.MissedByAntiphon, quality.Findings).ShouldBe((1, 1));
        quality.BySeverity.ShouldBe([new("minor", 1)]);
    }

    [Test]
    public void C2556_rank_changes_match_keys_and_share_changes_use_percentage_points()
    {
        var now = TeamNumbers(Week, Since, Until);
        var before = TeamNumbers(WeekBefore, PreviousSince, Since) with
        {
            Volume = new(5, 15, 3, 5, 4, 3, 1, 0.75),
            Speed = now.Speed with { ApprovalHoursMedian = 3, ApprovalHoursP90 = 4, GateWaitWorkingHoursMedian = 1, WaitingAtEnd = 3 },
            Quality = now.Quality with { Fixed = 3, FixedShare = 0.5, Dismissed = 1, DismissedShare = 0.167 },
            Hotspots = new([new("acme/web", 7), new("ACME/api", 2)], [new("other", 9), new("sql", 4)], [new("naming", 5, 4, 0.8)]),
            People = new([new("Lee", 3, 3)], [new("lee", 3, 4)], [new("sam", 3, 3)]),
        };
        var text = ReviewStats.Render(new(ReviewStats.TeamKind, Team, now, before, "", false), ReviewStats.Weekly, ReviewStats.TeamSections, true);
        text.ShouldContain("11 rounds (−4)");
        text.ShouldContain("approved 2 (−2): 1 by the bot (−2) (50%, −25 pp), 1 by people");
        text.ShouldContain("2h median (−1h) (p90 3h (−1h))");
        text.ShouldContain("4h working median (+3h)");
        text.ShouldContain("1 PR waiting over 8 working hours now (−2)");
        text.ShouldContain("17% fixed (−33.3 pp) (1, −2)");
        text.ShouldContain("50% dismissed (+33.3 pp)");
        text.ShouldContain("repos acme/api (5, +3), acme/web (1, −6)");
        text.ShouldContain("checks naming (4), sql (2, −2)");
        text.ShouldContain("naming (3 (−1) of 4 (−1))");
        text.ShouldContain("top approvers @lee (1, −2)");
        text.ShouldContain("@kim (1, 6h working median), @lee (1 (−2), 2h working median (−2h))");
        text.ShouldContain("@sam (3.5 (+0.5) over 2 PRs (−1))");
    }

    [Test]
    public void The_digest_says_each_section_with_the_change_from_the_previous_period_and_links_the_stats_page()
    {
        var stats = new ReviewStatsDto(ReviewStats.TeamKind, Team, TeamNumbers(Week, Since, Until), TeamNumbers(WeekBefore, PreviousSince, Since),
            ReviewStats.PageLink(Base, ReviewStats.TeamKind, Team, Since, Until), false);
        stats.Link.ShouldBe("https://antiphon.test/reviews/stats/teams/acme/payments?since=2026-12-07T09%3A00%3A00Z&until=2026-12-14T09%3A00%3A00Z");

        ReviewStats.Render(stats, ReviewStats.Weekly, ReviewStats.TeamSections, showPeople: true).ShouldBe(string.Join('\n',
            "**Review stats for acme/payments, the week to Mon 14 Dec 09:00 UTC** ([stats](" + stats.Link + "))",
            "**Volume:** 4 PRs (+3) reviewed, 11 rounds (+9), 3 rounds/PR median (+1) (p90 4 (+2)); approved 2 (+2): 1 by the bot (+1) (50%), 1 by people (+1)",
            "**Speed:** first review 1h median (+0.5h) (p90 2h (+1.5h)); first review to approval 2h median (p90 3h); 2 human gates (+2) decided after 4h working median; " +
            "1 over the 8h SLA (+1); 1 PR waiting over 8 working hours now (+1)",
            "**Quality:** 6 findings (+6) (1 blocker (+1), 2 major (+2), 2 minor (+2), 1 nit (+1)); 17% fixed (1, +1), 17% deferred, 50% dismissed, 17% disputed; " +
            "1 raised by people that Antiphon missed (+1); 3 dropped by the verifier (+3)",
            "**Cost:** $6.00 (+$2.00), $1.50/PR (−$2.50), $0.55/round (−$1.45); most: acme/api#2 $3.00, acme/web#3 $2.00, acme/api#1 $1.00; 60% of the $10.00 cap (+20 pp)",
            "**Hot spots:** repos acme/api (5), acme/web (1); checks naming (4), sql (2); often dismissed (tuning candidates): naming (3 of 4)",
            "**People:** top approvers @lee (1); gate pick-ups @kim (1, 6h working median), @lee (1, 2h working median); most rounds per PR @sam (3.5 over 2 PRs)"));

        var daily = ReviewStats.Render(stats, ReviewStats.Daily, [ReviewStats.Volume, ReviewStats.Speed, ReviewStats.Cost, ReviewStats.People], showPeople: false);
        daily.ShouldStartWith("**Review stats for acme/payments, the day to Mon 14 Dec 09:00 UTC**");
        daily.Split('\n').Select(l => l.Split(':')[0]).ShouldBe(["**Review stats for acme/payments, the day to Mon 14 Dec 09", "**Volume", "**Speed", "**Cost"],
            "the people section shows in the weekly digest only");

        var dana = ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.PersonalKind, "dana", 8, null, Exclude, Week, Team),
            Week.Where(r => r.Dto.Author == "dana").ToList(), Data, Since, Until);
        var before = ReviewStats.Numbers(new ReviewStats.Scope(ReviewStats.PersonalKind, "dana", 8, null, Exclude, WeekBefore, Team), WeekBefore, Data,
            PreviousSince, Since);
        var personal = ReviewStats.Render(new ReviewStatsDto(ReviewStats.PersonalKind, "dana", dana, before,
            ReviewStats.PageLink(Base, ReviewStats.PersonalKind, "dana", Since, Until), false), ReviewStats.Weekly, ReviewStats.PersonalSections, false);
        personal.ShouldStartWith("**Review stats for you, the week to Mon 14 Dec 09:00 UTC** ([stats](https://antiphon.test/reviews/stats/people/dana?since=");
        personal.ShouldContain("\n**Quality:** 5 findings (+5) received (1 blocker (+1), 1 major (+1), 2 minor (+2), 1 nit (+1))");
        personal.ShouldContain("\n**Speed:** first review 1.3h median (+0.8h) (p90 2h (+1.5h)); your PRs waited for approval 2h median (p90 3h);");
        personal.ShouldEndWith("\n**Handled:** 1 gate (+1) decided (1 approved (+1)), 1.5h working median from the gate opening; " +
                               "acme/payments median 3 rounds/PR (+1) and $1.50/PR (−$2.50) (you: 2 and $2.00 (−$2.00))");
        personal.ShouldNotContain("**Hot spots:**");
    }

    /// <summary>
    /// GitHub #298 leftovers: the stats pages chart the period's trend, so the period is cut into buckets (4 hours up to two days, a day up
    /// to 45 days, else a week; the last ends at the period's end) and each bucket's point is that bucket's numbers. The buckets' PRs,
    /// rounds, findings and cost add up to the period's. The personal digest links the person's profile (#289) next to the stats page.
    /// </summary>
    [Test]
    public void GH298_the_trend_buckets_add_up_to_the_period_and_the_personal_digest_links_the_profile()
    {
        ReviewStats.Buckets(Since, Since.AddDays(1)).Select(b => b.Until - b.Since).Distinct().ShouldBe([TimeSpan.FromHours(4)]);
        ReviewStats.Buckets(Since, Since.AddDays(1)).Count.ShouldBe(6);
        var week = ReviewStats.Buckets(Since, Until);
        week.Count.ShouldBe(7);
        (week[0].Since, week[^1].Until).ShouldBe((Since, Until));
        var quarter = ReviewStats.Buckets(Since, Since.AddDays(92));
        quarter.Count.ShouldBe(14, "a week each, the last two days short");
        quarter[^1].Until.ShouldBe(Since.AddDays(92));

        var total = TeamNumbers(Week, Since, Until);
        var points = week.Select(b => ReviewStats.Point(TeamNumbers(Week.Where(r => r.Dto.StartedAt >= b.Since && r.Dto.StartedAt < b.Until).ToList(),
            b.Since, b.Until))).ToList();
        points.Sum(p => p.PullRequests).ShouldBe(total.Volume.PullRequests);
        points.Sum(p => p.Rounds).ShouldBe(total.Volume.Rounds);
        points.Sum(p => p.Findings).ShouldBe(total.Quality.Findings);
        points.Sum(p => p.CostUsd).ShouldBe(total.Cost.CostUsd);

        ReviewStats.ProfileLink(Base, "dana").ShouldBe("https://antiphon.test/people/dana");
        var personal = ReviewStats.Render(new ReviewStatsDto(ReviewStats.PersonalKind, "dana", total, total,
            ReviewStats.PageLink(Base, ReviewStats.PersonalKind, "dana", Since, Until), false, points, ReviewStats.ProfileLink(Base, "dana")),
            ReviewStats.Weekly, [ReviewStats.Volume], false);
        personal.ShouldContain("&until=2026-12-14T09%3A00%3A00Z) · [profile](https://antiphon.test/people/dana))");
    }

    [Test]
    public void Digest_schedules_are_typed_with_defaults_and_a_team_layer_sets_its_own_channel_and_an_org_layer_turns_it_off()
    {
        var defaults = ReviewStats.ForTeam(new ReviewStatsDigestsSettings(), Team, null, null);
        (defaults.Enabled, defaults.Daily.Enabled, defaults.Weekly.Enabled, defaults.People, defaults.WaitingHours, defaults.Channel)
            .ShouldBe((true, true, true, ReviewStats.PeopleWeekly, 8.0, (string?)null));
        defaults.Daily.Sections.ShouldBe([ReviewStats.Volume, ReviewStats.Speed, ReviewStats.Cost]);
        defaults.Weekly.Sections.ShouldBe(ReviewStats.TeamSections);
        defaults.Daily.Length.ShouldBe(TimeSpan.FromDays(1));
        defaults.Weekly.Length.ShouldBe(TimeSpan.FromDays(7));
        var wednesday = new DateTime(2026, 12, 16, 9, 40, 0, DateTimeKind.Utc);
        ReviewChasers.LatestSlot(defaults.Weekly.Slots, TimeZoneInfo.Utc, wednesday).ShouldBe(At(14, 9), "Mondays at 09:00");
        ReviewChasers.LatestSlot(defaults.Daily.Slots, TimeZoneInfo.Utc, wednesday).ShouldBe(At(16, 9), "weekdays at 09:00");

        var instance = new ReviewStatsDigestsSettings
        {
            Team = new ReviewStatsTeamDigestSettings
            {
                Channel = "slack:CALL", Channels = new() { [Team] = "slack:CPAY" }, People = "always",
                Daily = new ReviewStatsDigestScheduleSettings { Enabled = false },
                Weekly = new ReviewStatsDigestScheduleSettings { Times = ["08:30"], Days = "Fri", Sections = ["Cost", "volume"], CostCapUsd = 50 },
            },
            ExcludeAuthors = ["@svc-bot"],
        };
        var configured = ReviewStats.ForTeam(instance, Team, null, null);
        (configured.Channel, configured.People, configured.Daily.Enabled, configured.Weekly.CapUsd).ShouldBe(("slack:CPAY", "always", false, (decimal?)50));
        configured.Weekly.Sections.ShouldBe([ReviewStats.Cost, ReviewStats.Volume]);
        configured.ExcludeAuthors.ShouldBe(["svc-bot"]);
        ReviewStats.ForTeam(instance, "acme/other", null, null).Channel.ShouldBe("slack:CALL");

        var teamLayer = JsonNode.Parse("""{ "team": { "Channel": "slack:CLAYER", "timeZone": "America/New_York", "weekly": { "times": ["10:00"] } } }""");
        var layered = ReviewStats.ForTeam(instance, Team, null, teamLayer);
        (layered.Channel, layered.TimeZone, layered.Weekly.Sections.Count).ShouldBe(("slack:CLAYER", "America/New_York", 6),
            "a layer's weekly replaces the schedule whole, so its sections are the defaults");
        ReviewStats.ForTeam(instance, Team, JsonNode.Parse("""{ "team": { "off": true } }"""), null).Enabled.ShouldBeFalse();

        var personal = ReviewStats.ForPersonal(null);
        (personal.Enabled, personal.Daily.Enabled, personal.Weekly.Enabled, personal.OptIn).ShouldBe((true, false, true, true));
        personal.Weekly.Sections.ShouldBe(ReviewStats.PersonalSections);
        ReviewStats.ForPersonal(new ReviewStatsDigestsSettings
        {
            Personal = new ReviewStatsPersonalDigestSettings { Daily = new ReviewStatsDigestScheduleSettings { Times = ["17:00"] }, OptIn = false },
        }).ShouldSatisfyAllConditions(p => p.Daily.Enabled.ShouldBeTrue("a daily schedule that is set is on"), p => p.OptIn.ShouldBeFalse());
    }

    [Test]
    public void The_problems_of_a_stats_digest_policy_name_each_key()
    {
        ReviewStats.Problems("Review:Policy:StatsDigests", new ReviewStatsDigestsSettings
        {
            Team = new ReviewStatsTeamDigestSettings
            {
                Daily = new ReviewStatsDigestScheduleSettings { Times = ["9.00"], Days = "Funday", Sections = ["volume", "handled"] },
                Weekly = new ReviewStatsDigestScheduleSettings { CostCapUsd = -1 },
                TimeZone = "Mars/Olympus_Mons", Channel = "#team-reviews", Channels = new() { ["payments"] = "slack:C1" }, People = "sometimes",
                WaitingHours = 1000,
            },
            Personal = new ReviewStatsPersonalDigestSettings { Weekly = new ReviewStatsDigestScheduleSettings { Sections = ["people"] } },
        }).ShouldBe(
        [
            "Review:Policy:StatsDigests:Team:Daily:Times: '9.00' is not a time of day (HH:mm, for example 09:00).",
            "Review:Policy:StatsDigests:Team:Daily:Days: 'Funday' is not a set of days (Mon-Fri, Daily, or names such as Mon,Wed,Fri).",
            "Review:Policy:StatsDigests:Team:Daily:Sections: 'handled' is not one of volume, speed, quality, cost, hotspots, people.",
            "Review:Policy:StatsDigests:Team:Weekly:CostCapUsd: -1 is below 0.",
            "Review:Policy:StatsDigests:Personal:Weekly:Sections: 'people' is not one of volume, speed, quality, cost, handled.",
            "Review:Policy:StatsDigests:Team:TimeZone: 'Mars/Olympus_Mons' is not a known time zone (an IANA name such as Europe/London).",
            "Review:Policy:StatsDigests:Team:Channel: '#team-reviews' is not provider:conversationId (for example slack:C0123ABC).",
            "Review:Policy:StatsDigests:Team:Channels: 'payments' is not a team (org/team).",
            "Review:Policy:StatsDigests:Team:People: 'sometimes' is not weekly, always or never.",
            "Review:Policy:StatsDigests:Team:WaitingHours: 1000 is outside 0 to 720.",
        ]);
        ReviewStats.Problems("Review:Policy:StatsDigests", null).ShouldBeEmpty();
        ReviewStats.Problems("Review:Policy:StatsDigests", new ReviewStatsDigestsSettings()).ShouldBeEmpty();
    }
}
