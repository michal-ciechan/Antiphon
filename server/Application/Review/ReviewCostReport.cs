using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #276: one round (iteration) of a run in the cost report: what started it (<see cref="Kind"/> push, command or other), its cost
/// (the iteration's node executions, reviewer fan-out items included), the findings raised and fixed before the next round, whether a person
/// responded to a finding before the next round (<see cref="BotOnly"/> when nobody did), whether it routed to the bot-round limit, and
/// whether it was a push within the rapid follow-up minutes of the previous round's start.
/// </summary>
public sealed record ReviewCostRoundDto(int Iteration, int Round, string Trigger, string Kind, DateTime StartedAt, double? MinutesSincePrevious,
    decimal CostUsd, int FindingsRaised, int FindingsFixed, bool BotOnly, bool HitLimit, bool RapidFollowUp)
{
    /// <summary>GitHub #279: the part of <see cref="CostUsd"/> that reviewer calls a later push superseded spent before they were stopped.</summary>
    public decimal SupersededCostUsd { get; init; }
}

/// <summary>A run (pull request review) of the report: its author, team (by the report's <c>teamBy</c>), rounds and stored cost.</summary>
public sealed record ReviewCostRunDto(Guid RunId, string Repo, int? PrNumber, string Title, string Author, bool Bot, string Team,
    DateTime StartedAt, int Rounds, decimal CostUsd, string? Url = null);

/// <summary>
/// GitHub #276: <c>GET /api/review-costs/runs/{runId}</c>: one pull request's rounds. <see cref="OtherCostUsd"/> is the run's stored cost
/// the rounds do not hold (an execution outside every iteration), so the rounds plus it are the run's cost.
/// </summary>
public sealed record ReviewCostRunDetailDto(ReviewCostRunDto Run, IReadOnlyList<ReviewCostRoundDto> Rounds, decimal OtherCostUsd, int RapidMinutes);

/// <summary>One row of the author, team or repo view (or the total): the runs it holds and their rounds, costs and findings.</summary>
public sealed record ReviewCostRowDto(string Key)
{
    public bool Bot { get; init; }
    public int PullRequests { get; init; }
    public int Rounds { get; init; }
    public double RoundsPerPrMedian { get; init; }
    public int RoundsPerPrMax { get; init; }
    public decimal CostUsd { get; init; }
    public decimal CostPerPr { get; init; }
    public decimal CostPerRound { get; init; }
    public int BotOnlyRounds { get; init; }
    public int PushRounds { get; init; }
    public int CommandRounds { get; init; }
    public int OtherRounds { get; init; }
    public int RapidFollowUps { get; init; }
    public int FindingsRaised { get; init; }
    public int FindingsFixed { get; init; }
    public double FindingsRaisedPerRound { get; init; }
    public double FindingsFixedPerRound { get; init; }
    public int LimitRounds { get; init; }

    /// <summary>GitHub #279: what superseded reviewer calls spent; part of <see cref="CostUsd"/>.</summary>
    public decimal SupersededCostUsd { get; init; }

    /// <summary>Rounds per pull request, oldest run first (the sparkline).</summary>
    public IReadOnlyList<int> RoundsPerPr { get; init; } = [];

    /// <summary>The row's runs, newest first (empty on the total).</summary>
    public IReadOnlyList<ReviewCostRunDto> Runs { get; init; } = [];
}

/// <summary>GitHub #276: <c>GET /api/review-costs/{authors|teams|repos}</c>. Every run is in exactly one row, so the rows add up to the total.</summary>
public sealed record ReviewCostReportDto(string By, DateTime Since, DateTime Until, string TeamBy, int RapidMinutes, bool Bots, string? Team,
    string? Repo, bool Truncated, ReviewCostRowDto Total, IReadOnlyList<ReviewCostRowDto> Rows);

public sealed record ReviewCostReportRequest(int? Days, DateTime? Since, string? Team, string? Repo, bool? Bots, string? TeamBy, int? RapidMinutes);

/// <summary>GitHub #276: per-author, per-team and per-repo review rounds and cost, and one pull request's rounds.</summary>
public static class ReviewCostReport
{
    public const string Authors = "authors";
    public const string Teams = "teams";
    public const string Repos = "repos";
    public const string TeamByAuthor = "author";
    public const string TeamByOwner = "owner";
    public const string Push = "push";
    public const string Command = "command";
    public const string Other = "other";
    public const string NoTeam = "(no team)";
    public const string UnknownAuthor = "(unknown)";
    public const string TotalKey = "(total)";

    /// <summary>A round's kind by its trigger: a push, a command (<c>manual</c>, <c>another-round</c>, <c>recheck</c>), or other.</summary>
    public static string KindOf(string trigger) => trigger switch
    {
        "push" => Push,
        "manual" or "another-round" or "recheck" => Command,
        _ when ReviewCommand.RequestedBy(trigger) is not null => Command,
        _ => Other,
    };

    /// <summary>A bot author: a login with the <c>[bot]</c> suffix (GitHub apps such as dependency and generator bots).</summary>
    public static bool IsBot(string login) => login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);

    /// <summary>A run's rounds in iteration order; the window of a round runs to the next round's start (the first one also holds earlier times).</summary>
    public static IReadOnlyList<ReviewCostRoundDto> Rounds(IEnumerable<ReviewCostIterationRow> iterations, IEnumerable<ReviewCostNodeRow> nodes,
        IEnumerable<ReviewCostFindingRow> findings, IEnumerable<ReviewCostHumanEventRow> humanEvents, int rapidMinutes)
    {
        var ordered = iterations.OrderBy(i => i.Iteration).ToList();
        var byIteration = nodes.GroupBy(n => n.Iteration).ToDictionary(g => g.Key,
            g => (Cost: g.Sum(n => n.CostUsd), Limit: g.Any(n => n.HitLimit), Superseded: g.Sum(n => n.SupersededCostUsd)));
        var own = findings.Where(f => !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)).ToList();
        var responses = humanEvents.Select(e => e.At).ToList();
        var rounds = new List<ReviewCostRoundDto>(ordered.Count);
        for (var k = 0; k < ordered.Count; k++)
        {
            var iteration = ordered[k];
            var next = k + 1 < ordered.Count ? ordered[k + 1].StartedAt : DateTime.MaxValue;
            var first = k == 0;
            bool In(DateTime at) => at < next && (first || at >= iteration.StartedAt);
            double? since = first ? null : Math.Round((iteration.StartedAt - ordered[k - 1].StartedAt).TotalMinutes, 1);
            var kind = KindOf(iteration.Trigger);
            byIteration.TryGetValue(iteration.Iteration, out var node);
            rounds.Add(new ReviewCostRoundDto(iteration.Iteration, iteration.Round, iteration.Trigger, kind, iteration.StartedAt, since,
                node.Cost, own.Count(f => In(f.CreatedAt)), own.Count(f => f.FixedAt is { } at && In(at)), !responses.Any(In), node.Limit,
                kind == Push && since is { } minutes && minutes <= rapidMinutes) { SupersededCostUsd = node.Superseded });
        }

        return rounds;
    }

    /// <summary>The team a run counts under: the author's first effective team by key, or the subject's first code-owner team.</summary>
    public static string TeamOf(ReviewCostRunRow run, string teamBy, IReadOnlyDictionary<string, string> authorTeams) =>
        teamBy == TeamByOwner
            ? run.OwnerTeams.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? NoTeam
            : authorTeams.TryGetValue(run.AuthorLogin, out var team) ? team : NoTeam;

    /// <summary>Each login's first effective team by key (logins compared case-insensitively).</summary>
    public static IReadOnlyDictionary<string, string> AuthorTeams(IEnumerable<ReviewCostTeamMember> members) => members
        .GroupBy(m => m.Login, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Select(m => m.TeamKey).Order(StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);

    public sealed record Run(ReviewCostRunDto Dto, IReadOnlyList<ReviewCostRoundDto> Rounds);

    /// <summary>The report's runs: each run's rounds and team, with bot-authored runs left out when <paramref name="bots"/> is false.</summary>
    public static IReadOnlyList<Run> Runs(ReviewCostData data, IReadOnlyDictionary<string, string> authorTeams, string teamBy, int rapidMinutes,
        bool bots, string? team)
    {
        var iterations = data.Iterations.ToLookup(i => i.RunId);
        var nodes = data.Nodes.ToLookup(n => n.RunId);
        var findings = data.Findings.ToLookup(f => f.RunId);
        var events = data.HumanEvents.ToLookup(e => e.RunId);
        var runs = new List<Run>();
        foreach (var row in data.Runs)
        {
            var author = string.IsNullOrWhiteSpace(row.AuthorLogin) ? UnknownAuthor : row.AuthorLogin;
            var bot = IsBot(author);
            if (bot && !bots)
                continue;
            var runTeam = TeamOf(row, teamBy, authorTeams);
            if (team is { Length: > 0 } && !string.Equals(runTeam, team, StringComparison.OrdinalIgnoreCase))
                continue;
            var rounds = Rounds(iterations[row.RunId], nodes[row.RunId], findings[row.RunId], events[row.RunId], rapidMinutes);
            runs.Add(new Run(new ReviewCostRunDto(row.RunId, row.Repo, row.PrNumber, row.Title, author, bot, runTeam, row.StartedAt, rounds.Count,
                row.CostUsd, row.Url), rounds));
        }

        return runs;
    }

    /// <summary>One row over <paramref name="runs"/>; costs are the runs' stored costs, so a row's cost is the sum of its run costs.</summary>
    public static ReviewCostRowDto Row(string key, IReadOnlyList<Run> runs, bool withRuns)
    {
        var rounds = runs.SelectMany(r => r.Rounds).ToList();
        var perPr = runs.Select(r => r.Dto.Rounds).ToList();
        var cost = runs.Sum(r => r.Dto.CostUsd);
        var raised = rounds.Sum(r => r.FindingsRaised);
        var fixedCount = rounds.Sum(r => r.FindingsFixed);
        return new ReviewCostRowDto(key)
        {
            Bot = runs.Count > 0 && runs.All(r => r.Dto.Bot),
            PullRequests = runs.Count,
            Rounds = rounds.Count,
            RoundsPerPrMedian = Median(perPr),
            RoundsPerPrMax = perPr.Count == 0 ? 0 : perPr.Max(),
            CostUsd = cost,
            CostPerPr = runs.Count == 0 ? 0 : Math.Round(cost / runs.Count, 6),
            CostPerRound = rounds.Count == 0 ? 0 : Math.Round(cost / rounds.Count, 6),
            BotOnlyRounds = rounds.Count(r => r.BotOnly),
            PushRounds = rounds.Count(r => r.Kind == Push),
            CommandRounds = rounds.Count(r => r.Kind == Command),
            OtherRounds = rounds.Count(r => r.Kind == Other),
            RapidFollowUps = rounds.Count(r => r.RapidFollowUp),
            FindingsRaised = raised,
            FindingsFixed = fixedCount,
            FindingsRaisedPerRound = rounds.Count == 0 ? 0 : Math.Round((double)raised / rounds.Count, 2),
            FindingsFixedPerRound = rounds.Count == 0 ? 0 : Math.Round((double)fixedCount / rounds.Count, 2),
            LimitRounds = rounds.Count(r => r.HitLimit),
            SupersededCostUsd = rounds.Sum(r => r.SupersededCostUsd),
            RoundsPerPr = withRuns ? runs.OrderBy(r => r.Dto.StartedAt).Select(r => r.Dto.Rounds).ToList() : [],
            Runs = withRuns ? runs.OrderByDescending(r => r.Dto.StartedAt).Select(r => r.Dto).ToList() : [],
        };
    }

    /// <summary>The rows of a view, most expensive first: by author login (case ignored), team or repository (case ignored).</summary>
    public static IReadOnlyList<ReviewCostRowDto> Rows(string by, IReadOnlyList<Run> runs)
    {
        Func<Run, string> key = by switch
        {
            Authors => r => r.Dto.Author,
            Teams => r => r.Dto.Team,
            Repos => r => r.Dto.Repo,
            _ => throw new ArgumentOutOfRangeException(nameof(by), by, "authors, teams or repos"),
        };
        return runs.GroupBy(key, by == Teams ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
            .Select(g => Row(g.Key, g.ToList(), withRuns: true))
            .OrderByDescending(r => r.CostUsd).ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static double Median(IReadOnlyList<int> values)
    {
        if (values.Count == 0)
            return 0;
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    public static readonly string[] CsvColumns =
    [
        "key", "bot", "pullRequests", "rounds", "roundsPerPrMedian", "roundsPerPrMax", "costUsd", "costPerPr", "costPerRound", "botOnlyRounds",
        "pushRounds", "commandRounds", "otherRounds", "rapidFollowUps", "findingsRaised", "findingsFixed", "findingsRaisedPerRound",
        "findingsFixedPerRound", "limitRounds", "supersededCostUsd",
    ];

    /// <summary>The view as CSV: one line per row, then the total.</summary>
    public static string Csv(ReviewCostReportDto report)
    {
        var text = new StringBuilder().AppendJoin(',', CsvColumns).Append('\n');
        foreach (var row in report.Rows.Append(report.Total))
        {
            object[] values =
            [
                row.Key, row.Bot, row.PullRequests, row.Rounds, row.RoundsPerPrMedian, row.RoundsPerPrMax, row.CostUsd, row.CostPerPr,
                row.CostPerRound, row.BotOnlyRounds, row.PushRounds, row.CommandRounds, row.OtherRounds, row.RapidFollowUps, row.FindingsRaised,
                row.FindingsFixed, row.FindingsRaisedPerRound, row.FindingsFixedPerRound, row.LimitRounds, row.SupersededCostUsd,
            ];
            text.AppendJoin(',', values.Select(Cell)).Append('\n');
        }

        return text.ToString();
    }

    private static string Cell(object value) => value switch
    {
        string s => Text(s),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>A text cell: a leading formula character is neutralised with a quote mark, and a cell with a separator is quoted.</summary>
    private static string Text(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@')
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}

/// <summary>
/// GitHub #276: reads the cost report for the runs the viewer may read (the runs list's scope). The window is the runs started in the last
/// <c>days</c> (7, 30 or 90; any 1..366) or since <c>since</c>; dry runs and eval runs are left out.
/// </summary>
public sealed class ReviewCostReportQuery(ReviewReadScope reads, ReviewViewer viewer, IReviewCostReportStore store, TimeProvider time)
{
    public const int MaxRuns = 5000;
    public const int DefaultDays = 30;
    public const int DefaultRapidMinutes = 10;

    public async Task<ReviewCostReportDto> ReportAsync(string by, ReviewCostReportRequest request, CancellationToken ct)
    {
        var view = by.Trim().ToLowerInvariant();
        if (view is not (ReviewCostReport.Authors or ReviewCostReport.Teams or ReviewCostReport.Repos))
            throw new BadRequestException("The view must be authors, teams or repos.");
        var (teamBy, rapid) = Options(request.TeamBy, request.RapidMinutes);
        if (request.Days is { } days && days is < 1 or > 366)
            throw new BadRequestException("days must be between 1 and 366.");
        var until = time.GetUtcNow().UtcDateTime;
        var since = request.Since is { } start
            ? DateTime.SpecifyKind(start.Kind == DateTimeKind.Local ? start.ToUniversalTime() : start, DateTimeKind.Utc)
            : until.AddDays(-(request.Days ?? DefaultDays));
        if (since >= until)
            throw new BadRequestException("since must be in the past.");
        var repo = string.IsNullOrWhiteSpace(request.Repo) ? null : request.Repo.Trim();
        var team = string.IsNullOrWhiteSpace(request.Team) ? null : request.Team.Trim();
        var data = await store.LoadAsync(reads.ScopeFor(viewer),
            new ReviewCostQuery(since, until, repo, null, MaxRuns, ReviewRoundsPolicy.RouteBotRoundLimit), ct);
        var members = teamBy == ReviewCostReport.TeamByAuthor ? await store.TeamMembersAsync(ct) : [];
        var bots = request.Bots ?? true;
        var runs = ReviewCostReport.Runs(data, ReviewCostReport.AuthorTeams(members), teamBy, rapid, bots, team);
        return new ReviewCostReportDto(view, since, until, teamBy, rapid, bots, team, repo, data.Truncated,
            ReviewCostReport.Row(ReviewCostReport.TotalKey, runs, withRuns: false), ReviewCostReport.Rows(view, runs));
    }

    public async Task<ReviewCostRunDetailDto> RunAsync(Guid runId, string? teamBy, int? rapidMinutes, CancellationToken ct)
    {
        var (by, rapid) = Options(teamBy, rapidMinutes);
        var data = await store.LoadAsync(reads.ScopeFor(viewer),
            new ReviewCostQuery(DateTime.MinValue, DateTime.MaxValue, null, runId, 1, ReviewRoundsPolicy.RouteBotRoundLimit), ct);
        var members = by == ReviewCostReport.TeamByAuthor ? await store.TeamMembersAsync(ct) : [];
        var run = ReviewCostReport.Runs(data, ReviewCostReport.AuthorTeams(members), by, rapid, bots: true, team: null).SingleOrDefault()
            ?? throw new NotFoundException("Review run", runId);
        return new ReviewCostRunDetailDto(run.Dto, run.Rounds, run.Dto.CostUsd - run.Rounds.Sum(r => r.CostUsd), rapid);
    }

    private static (string TeamBy, int Rapid) Options(string? teamBy, int? rapidMinutes)
    {
        var by = string.IsNullOrWhiteSpace(teamBy) ? ReviewCostReport.TeamByAuthor : teamBy.Trim().ToLowerInvariant();
        if (by is not (ReviewCostReport.TeamByAuthor or ReviewCostReport.TeamByOwner))
            throw new BadRequestException("teamBy must be author or owner.");
        var rapid = rapidMinutes ?? DefaultRapidMinutes;
        if (rapid is < 1 or > 1440)
            throw new BadRequestException("rapidMinutes must be between 1 and 1440.");
        return (by, rapid);
    }
}
