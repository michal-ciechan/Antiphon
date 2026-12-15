using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #276: review rounds and cost per PR author, team and repository. A round is an iteration: its trigger kind, its node costs, the
/// findings raised and fixed before the next round, bot-only when nobody responded, and a rapid follow-up when a push came within the
/// minutes of the previous round. Every run is in one row of each view, so the rows add up to the total, which is the sum of run costs.
/// </summary>
[Category("Unit")]
public class ReviewCostReportTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Rough = Guid.NewGuid(), Tidy = Guid.NewGuid(), Bot = Guid.NewGuid();

    private static ReviewCostData Data() => new(
        [
            new(Rough, "Acme/Widgets", 7, "Rough PR", "dana", ["payments-core"], 1.20m, Now.AddDays(-3)),
            new(Tidy, "acme/widgets", 8, "Tidy PR", "Ellis", [], 0.30m, Now.AddDays(-2)),
            new(Bot, "Acme/Infra", 9, "Bump lib", "dependabot[bot]", ["platform"], 0.10m, Now.AddDays(-1)),
        ],
        [
            new(Rough, 1, 1, "opened", Now.AddDays(-3)),
            new(Rough, 2, 2, "push", Now.AddDays(-3).AddMinutes(4)),
            new(Rough, 3, 3, "push", Now.AddDays(-3).AddMinutes(30)),
            new(Rough, 4, 3, "recheck", Now.AddDays(-3).AddMinutes(32)),
            new(Tidy, 1, 1, "opened", Now.AddDays(-2)),
            new(Tidy, 2, 2, "push", Now.AddDays(-2).AddHours(3)),
            new(Bot, 1, 1, "opened", Now.AddDays(-1)),
        ],
        [
            new(Rough, 1, 0.50m, false, 0.12m), new(Rough, 2, 0.30m, false), new(Rough, 3, 0.25m, true), new(Rough, 4, 0.10m, false),
            new(Tidy, 1, 0.20m, false), new(Tidy, 2, 0.10m, false),
            new(Bot, 1, 0.10m, false),
        ],
        [
            new(Rough, Now.AddDays(-3).AddMinutes(1), ReviewFindingStatus.Fixed, [], Now.AddDays(-3).AddMinutes(5)),
            new(Rough, Now.AddDays(-3).AddMinutes(1), ReviewFindingStatus.Open, [], null),
            new(Rough, Now.AddDays(-3).AddMinutes(6), ReviewFindingStatus.Fixed, [], Now.AddDays(-3).AddMinutes(33)),
            new(Rough, Now.AddDays(-3).AddMinutes(2), ReviewFindingStatus.Open, [ReviewThreadSync.ExternalFlag], null),
            new(Tidy, Now.AddDays(-2).AddMinutes(1), ReviewFindingStatus.Fixed, [], Now.AddDays(-2).AddHours(3).AddMinutes(1)),
        ],
        [new(Tidy, Now.AddDays(-2).AddHours(1))],
        Truncated: false);

    [Test]
    public void A_runs_rounds_carry_trigger_kind_cost_findings_responses_and_rapid_follow_ups()
    {
        var data = Data();
        var rounds = ReviewCostReport.Rounds(data.Iterations.Where(i => i.RunId == Rough), data.Nodes.Where(n => n.RunId == Rough),
            data.Findings.Where(f => f.RunId == Rough), [], rapidMinutes: 10);

        rounds.Select(r => (r.Iteration, r.Kind, r.CostUsd, r.FindingsRaised, r.FindingsFixed, r.BotOnly, r.HitLimit, r.RapidFollowUp)).ShouldBe(
        [
            (1, ReviewCostReport.Other, 0.50m, 2, 0, true, false, false),
            (2, ReviewCostReport.Push, 0.30m, 1, 1, true, false, true),
            (3, ReviewCostReport.Push, 0.25m, 0, 0, true, true, false),
            (4, ReviewCostReport.Command, 0.10m, 0, 1, true, false, false),
        ]);
        rounds.Select(r => r.MinutesSincePrevious).ShouldBe([null, 4.0, 26.0, 2.0]);

        var tidy = ReviewCostReport.Rounds(data.Iterations.Where(i => i.RunId == Tidy), data.Nodes.Where(n => n.RunId == Tidy),
            data.Findings.Where(f => f.RunId == Tidy), data.HumanEvents.Where(e => e.RunId == Tidy), rapidMinutes: 10);
        tidy.Select(r => (r.BotOnly, r.FindingsRaised, r.FindingsFixed)).ShouldBe([(false, 1, 0), (true, 0, 1)],
            "the author answered the first round's finding before pushing");

        ReviewCostReport.KindOf("another-round").ShouldBe(ReviewCostReport.Command);
        ReviewCostReport.KindOf("base-moved").ShouldBe(ReviewCostReport.Other);
        ReviewCostReport.IsBot("Renovate[BOT]").ShouldBeTrue();
        ReviewCostReport.IsBot("dana").ShouldBeFalse();
        ReviewCostReport.Median([5, 1, 3, 2]).ShouldBe(2.5);
    }

    [Test]
    public void Author_team_and_repo_rows_each_add_up_to_the_total_of_run_costs()
    {
        var teams = ReviewCostReport.AuthorTeams([new("web", "dana"), new("payments-core", "DANA"), new("web", "ellis")]);
        var runs = ReviewCostReport.Runs(Data(), teams, ReviewCostReport.TeamByAuthor, 10, bots: true, team: null);
        var total = ReviewCostReport.Row(ReviewCostReport.TotalKey, runs, withRuns: false);

        total.CostUsd.ShouldBe(1.60m, "the sum of the runs' stored costs");
        total.PullRequests.ShouldBe(3);
        total.Rounds.ShouldBe(7);
        total.Runs.ShouldBeEmpty();
        foreach (var view in new[] { ReviewCostReport.Authors, ReviewCostReport.Teams, ReviewCostReport.Repos })
        {
            var rows = ReviewCostReport.Rows(view, runs);
            rows.Sum(r => r.CostUsd).ShouldBe(total.CostUsd, view);
            rows.Sum(r => r.Rounds).ShouldBe(total.Rounds, view);
            rows.Sum(r => r.PullRequests).ShouldBe(total.PullRequests, view);
        }

        var authors = ReviewCostReport.Rows(ReviewCostReport.Authors, runs);
        authors.Select(r => (r.Key, r.Bot, r.PullRequests, r.Rounds, r.CostUsd)).ShouldBe(
            [("dana", false, 1, 4, 1.20m), ("Ellis", false, 1, 2, 0.30m), ("dependabot[bot]", true, 1, 1, 0.10m)]);
        var dana = authors[0];
        (dana.PushRounds, dana.CommandRounds, dana.OtherRounds, dana.RapidFollowUps, dana.LimitRounds, dana.BotOnlyRounds)
            .ShouldBe((2, 1, 1, 1, 1, 4));
        (dana.FindingsRaised, dana.FindingsFixed, dana.CostPerRound, dana.RoundsPerPrMedian, dana.RoundsPerPrMax).ShouldBe((3, 2, 0.30m, 4.0, 4));
        dana.Runs.Single().Team.ShouldBe("payments-core", "the author's first team by key");
        dana.SupersededCostUsd.ShouldBe(0.12m, "GitHub #279: what superseded reviewer calls spent, part of the cost");
        runs.Single(r => r.Dto.RunId == Rough).Rounds[0].SupersededCostUsd.ShouldBe(0.12m);
        authors[1].SupersededCostUsd.ShouldBe(0m);

        ReviewCostReport.Rows(ReviewCostReport.Teams, runs).Select(r => r.Key).ShouldBe(["payments-core", "web", ReviewCostReport.NoTeam]);
        ReviewCostReport.Rows(ReviewCostReport.Repos, runs).Select(r => (r.Key, r.PullRequests)).ShouldBe([("Acme/Widgets", 2), ("Acme/Infra", 1)],
            "repository names are grouped with case ignored");
        var byOwner = ReviewCostReport.Runs(Data(), teams, ReviewCostReport.TeamByOwner, 10, bots: false, team: null);
        byOwner.Select(r => (r.Dto.Author, r.Dto.Team)).ShouldBe([("dana", "payments-core"), ("Ellis", ReviewCostReport.NoTeam)],
            "owner teams, and the bot's run left out");
        ReviewCostReport.Runs(Data(), teams, ReviewCostReport.TeamByAuthor, 10, bots: true, team: "WEB").Single().Dto.Author.ShouldBe("Ellis");
    }

    [Test]
    public async Task The_query_reads_the_window_and_one_runs_rounds_and_exports_csv()
    {
        var store = new Store(Data());
        var query = new ReviewCostReportQuery(new ReviewReadScope(null!, Options.Create(new ReviewSettings()), null!),
            new ReviewViewer("ops", null, []), store, new FakeTimeProvider(Now));

        var report = await query.ReportAsync("Authors", new ReviewCostReportRequest(7, null, null, " acme/widgets ", false, null, null), CancellationToken.None);
        store.Last!.Since.ShouldBe(Now.AddDays(-7));
        store.Last.Repo.ShouldBe("acme/widgets");
        store.Last.LimitOutcome.ShouldBe(ReviewRoundsPolicy.RouteBotRoundLimit);
        (report.By, report.TeamBy, report.RapidMinutes, report.Bots).ShouldBe(("authors", "author", 10, false));
        report.Total.CostUsd.ShouldBe(1.50m, "the repository filter leaves the two widgets runs");
        report.Rows.Sum(r => r.CostUsd).ShouldBe(report.Total.CostUsd);

        var csv = ReviewCostReport.Csv(report).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        csv[0].ShouldStartWith("key,bot,pullRequests,rounds,");
        csv[0].ShouldEndWith(",limitRounds,supersededCostUsd");
        csv[1].ShouldStartWith("dana,false,1,4,4,4,1.20,");
        csv[^1].ShouldStartWith("(total),false,2,6,");

        var detail = await query.RunAsync(Rough, null, 5, CancellationToken.None);
        detail.Rounds.Count.ShouldBe(4);
        detail.Rounds.Count(r => r.RapidFollowUp).ShouldBe(1);
        detail.OtherCostUsd.ShouldBe(0.05m, "the run's cost the rounds do not hold");
        store.Last.RunId.ShouldBe(Rough);

        await Should.ThrowAsync<BadRequestException>(() => query.ReportAsync("people", new(null, null, null, null, null, null, null), CancellationToken.None));
        await Should.ThrowAsync<BadRequestException>(() => query.ReportAsync("teams", new(0, null, null, null, null, null, null), CancellationToken.None));
        await Should.ThrowAsync<BadRequestException>(() => query.ReportAsync("teams", new(null, null, null, null, null, "lead", null), CancellationToken.None));
        await Should.ThrowAsync<NotFoundException>(() => query.RunAsync(Guid.NewGuid(), null, null, CancellationToken.None));
    }

    private sealed class Store(ReviewCostData data) : IReviewCostReportStore
    {
        public ReviewCostQuery? Last { get; private set; }

        public Task<ReviewCostData> LoadAsync(ReviewRunScope scope, ReviewCostQuery query, CancellationToken ct)
        {
            Last = query;
            var runs = data.Runs.Where(r => query.RunId is { } id ? r.RunId == id
                : r.StartedAt >= query.Since && (query.Repo is null || string.Equals(r.Repo, query.Repo, StringComparison.OrdinalIgnoreCase))).ToList();
            var ids = runs.Select(r => r.RunId).ToHashSet();
            return Task.FromResult(new ReviewCostData(runs, data.Iterations.Where(i => ids.Contains(i.RunId)).ToList(),
                data.Nodes.Where(n => ids.Contains(n.RunId)).ToList(), data.Findings.Where(f => ids.Contains(f.RunId)).ToList(),
                data.HumanEvents.Where(e => ids.Contains(e.RunId)).ToList(), false));
        }

        public Task<IReadOnlyList<ReviewCostTeamMember>> TeamMembersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewCostTeamMember>>([new("payments-core", "dana")]);
    }
}
