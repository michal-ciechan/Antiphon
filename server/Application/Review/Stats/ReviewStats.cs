using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Stats;

/// <summary>A count under a key (a severity, a repository, a check).</summary>
public sealed record ReviewStatsCountDto(string Key, int Count);

/// <summary>A pull request of the period and what its review cost.</summary>
public sealed record ReviewStatsPrDto(Guid RunId, string Repo, int? PrNumber, string Title, string Author, decimal CostUsd, string? Url);

/// <summary>A pull request still waiting at a human gate at the end of the period, and for how many working hours.</summary>
public sealed record ReviewStatsWaitingDto(Guid RunId, string Repo, int? PrNumber, string Title, string Gate, double WorkingHours, string? Url);

/// <summary>
/// A check's findings in the period and how many of them were dismissed. GitHub #335: the people's reactions on its findings' comments, positive
/// and negative, and <see cref="ReactionPrecision"/> (positive over both; null without any).
/// </summary>
public sealed record ReviewStatsCheckDto(string CheckId, int Findings, int Dismissed, double DismissalRate, int ReactionsPositive = 0,
    int ReactionsNegative = 0, double? ReactionPrecision = null);

/// <summary>A person and how many gates they decided (or approved), with the median working hours from the gate opening to their decision.</summary>
public sealed record ReviewStatsPersonDto(string Login, int Count, double? MedianWorkingHours);

/// <summary>An author with many review rounds per pull request (GitHub #276's pattern).</summary>
public sealed record ReviewStatsAuthorRoundsDto(string Login, int PullRequests, double RoundsPerPrMedian);

/// <summary>
/// Volume: the period's pull requests (runs started in it, as the #276 cost report counts them), their rounds, and how they were
/// approved: by a person (a review or approval gate decided Approve) or by the bot (a successful bot approval, no person's).
/// </summary>
public sealed record ReviewStatsVolumeDto(int PullRequests, int Rounds, double RoundsPerPrMedian, double RoundsPerPrP90, int Approved,
    int ApprovedByBot, int ApprovedByPeople, double BotApprovalShare);

/// <summary>
/// Speed, in hours: from the run's start (the PR opening, or the review request) to its first round's end, and from there to the approval;
/// the human gates decided in the period (their wait in working hours against the SLA), and the PRs waiting at a human gate past
/// <see cref="WaitingHours"/> working hours at the end of the period. <see cref="SlaBreaches"/> counts both the decided gates and the
/// still waiting ones over the SLA.
/// </summary>
public sealed record ReviewStatsSpeedDto(double? FirstReviewHoursMedian, double? FirstReviewHoursP90, double? ApprovalHoursMedian,
    double? ApprovalHoursP90, int GatesDecided, double? GateWaitWorkingHoursMedian, double SlaWorkingHours, int SlaBreaches, double WaitingHours,
    int WaitingAtEnd, IReadOnlyList<ReviewStatsWaitingDto> Waiting);

/// <summary>
/// Quality: the findings Antiphon raised on the period's PRs by severity and by where they ended (fixed, deferred, dismissed, disputed),
/// the findings people raised that Antiphon did not (imported external threads: a recall signal), and the candidates the verifier dropped.
/// </summary>
public sealed record ReviewStatsQualityDto(int Findings, IReadOnlyList<ReviewStatsCountDto> BySeverity, int Fixed, int Deferred, int Dismissed,
    int Disputed, double FixedShare, double DeferredShare, double DismissedShare, double DisputedShare, int MissedByAntiphon, int VerifierDrops);

/// <summary>Cost: the runs' stored costs (the #276 cost report's), per PR and per round, the most expensive PRs and the spend against a cap.</summary>
public sealed record ReviewStatsCostDto(decimal CostUsd, decimal CostPerPr, decimal CostPerRound, IReadOnlyList<ReviewStatsPrDto> TopPrs,
    decimal? CapUsd, double? CapShare);

/// <summary>Hot spots: the repositories and checks with the most findings, and the checks whose findings are often dismissed.</summary>
public sealed record ReviewStatsHotspotsDto(IReadOnlyList<ReviewStatsCountDto> Repos, IReadOnlyList<ReviewStatsCountDto> Checks,
    IReadOnlyList<ReviewStatsCheckDto> OftenDismissed)
{
    /// <summary>
    /// GitHub #335: the checks people's reactions call noisy: at least <see cref="ReviewStats.NoisyMinNegativeReactions"/> negative
    /// reactions and a reaction precision under <see cref="ReviewStats.NoisyReactionPrecision"/>, the lowest precision first.
    /// </summary>
    public IReadOnlyList<ReviewStatsCheckDto> NoisyByReactions { get; init; } = [];
}

/// <summary>People: the top approvers and gate pick-ups (to recognise them), and the authors with the most rounds per PR.</summary>
public sealed record ReviewStatsPeopleDto(IReadOnlyList<ReviewStatsPersonDto> TopApprovers, IReadOnlyList<ReviewStatsPersonDto> GatePickUps,
    IReadOnlyList<ReviewStatsAuthorRoundsDto> ManyRounds);

/// <summary>
/// A person's own part: the gates they decided in the period (approvals among them) and their median working hours from a gate opening to
/// their decision, and their team's medians (rounds and cost per PR) to compare with.
/// </summary>
public sealed record ReviewStatsHandledDto(int Gates, int Approvals, double? PickUpWorkingHoursMedian, string? Team, double? TeamRoundsPerPrMedian,
    decimal? TeamCostPerPrMedian);

/// <summary>The numbers of one period.</summary>
public sealed record ReviewStatsNumbersDto(DateTime Since, DateTime Until, ReviewStatsVolumeDto Volume, ReviewStatsSpeedDto Speed,
    ReviewStatsQualityDto Quality, ReviewStatsCostDto Cost, ReviewStatsHotspotsDto Hotspots, ReviewStatsPeopleDto People, ReviewStatsHandledDto? Handled)
{
    /// <summary>Nothing happened: no PR, no gate decided, none waiting, nothing handled. An empty period sends no digest.</summary>
    public bool Empty => Volume.PullRequests == 0 && Speed.GatesDecided == 0 && Speed.WaitingAtEnd == 0 && (Handled?.Gates ?? 0) == 0;
}

/// <summary>
/// GitHub #298: <c>GET /api/review-stats/teams/{org}/{team}</c> and <c>/people/{login}</c>: a team's or a person's review stats over a
/// period, with the previous period of the same length to compare, and the link to this page. The digests carry the same numbers.
/// </summary>
public sealed record ReviewStatsDto(string Kind, string Target, ReviewStatsNumbersDto Current, ReviewStatsNumbersDto Previous, string Link,
    bool Truncated, IReadOnlyList<ReviewStatsPointDto>? Series = null, string? Profile = null);

/// <summary>
/// GitHub #298: one bucket of the period's trend, for the stats page's charts: the PRs that started in it, their rounds, findings and
/// cost, and the human gates decided in it (the same numbers as the period's, over the bucket; <see cref="ReviewStats.Buckets"/>).
/// </summary>
public sealed record ReviewStatsPointDto(DateTime Since, DateTime Until, int PullRequests, int Rounds, int Findings, decimal CostUsd, int GatesDecided);

/// <summary>
/// GitHub #298: the review stats and their digests, without I/O. The numbers of a period are computed from the #276 cost report's runs (so
/// the PRs, rounds and cost are the cost report's) and the findings, gates and run times of <see cref="ReviewStatsData"/>.
/// </summary>
public static class ReviewStats
{
    public const string TeamKind = "team";
    public const string PersonalKind = "personal";
    public const string Daily = "daily";
    public const string Weekly = "weekly";

    /// <summary>Every stats digest is also this event, with the structured numbers, for external notifiers.</summary>
    public const string DigestEvent = "review.stats.digest";

    public const string Volume = "volume";
    public const string Speed = "speed";
    public const string Quality = "quality";
    public const string Cost = "cost";
    public const string Hotspots = "hotspots";
    public const string People = "people";
    public const string Handled = "handled";

    public static readonly IReadOnlyList<string> TeamSections = [Volume, Speed, Quality, Cost, Hotspots, People];
    public static readonly IReadOnlyList<string> PersonalSections = [Volume, Speed, Quality, Cost, Handled];

    public const string PeopleWeekly = "weekly";
    public const string PeopleAlways = "always";
    public const string PeopleNever = "never";

    /// <summary>A check is "often dismissed" with at least this many findings and this share dismissed.</summary>
    public const int NoisyMinFindings = 3;

    /// <summary>GitHub #335: a check is noisy by reactions from this many negative reactions, with a precision under <see cref="NoisyReactionPrecision"/>.</summary>
    public const int NoisyMinNegativeReactions = 2;

    public const double NoisyReactionPrecision = 0.5;
    public const double NoisyDismissalRate = 0.3;

    /// <summary>An author is listed under many rounds per PR with at least this many PRs and this median.</summary>
    public const int ManyRoundsMinPrs = 2;
    public const double ManyRoundsMedian = 3;

    private const int TopN = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex ChannelShape = new(@"^[a-z][a-z0-9_-]{0,31}:\S{1,300}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    // ---- configuration ----

    /// <summary>One digest schedule with its defaults applied: when it goes out (typed slots), what it shows and its cap.</summary>
    public sealed record Schedule(string Period, bool Enabled, ReviewChasers.Config Slots, IReadOnlyList<string> Sections, decimal? CapUsd)
    {
        public TimeSpan Length => Period == Weekly ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1);
    }

    public sealed record TeamConfig(bool Enabled, Schedule Daily, Schedule Weekly, string TimeZone, string? Channel, string People, double WaitingHours,
        IReadOnlyList<string> ExcludeAuthors)
    {
        public Schedule For(string period) => period == ReviewStats.Weekly ? Weekly : Daily;
    }

    public sealed record PersonalConfig(bool Enabled, Schedule Daily, Schedule Weekly, bool OptIn, string TimeZone, IReadOnlyList<string> ExcludeAuthors)
    {
        public Schedule For(string period) => period == ReviewStats.Weekly ? Weekly : Daily;
    }

    /// <summary>
    /// The team digests' settings for <paramref name="team"/>: the instance's <c>Review:Policy:StatsDigests:Team</c>, then the org layer's
    /// and the team layer's <c>statsDigests.team</c> key by key (a layer's <c>daily</c> or <c>weekly</c> replaces that schedule whole;
    /// <c>off: true</c> turns the team's digests off). A <c>channel</c> in the team layer wins over the instance's <c>Channels</c> entry.
    /// </summary>
    public static TeamConfig ForTeam(ReviewStatsDigestsSettings? instance, string team, JsonNode? orgLayer, JsonNode? teamLayer)
    {
        var merged = JsonSerializer.SerializeToNode(instance?.Team ?? new ReviewStatsTeamDigestSettings(), Json)!.AsObject();
        string? layerChannel = null;
        foreach (var layer in new[] { orgLayer, teamLayer })
        {
            if (layer?["team"] is not JsonObject settings)
                continue;
            foreach (var (key, value) in settings)
            {
                var name = key.ToLowerInvariant() switch
                {
                    "enabled" => "enabled", "off" => "off", "daily" => "daily", "weekly" => "weekly", "timezone" => "timeZone", "channel" => "channel",
                    "channels" => "channels", "people" => "people", "waitinghours" => "waitingHours", _ => null,
                };
                if (name is null)
                    continue;
                if (name == "off")
                {
                    if (value?.GetValueKind() == JsonValueKind.True)
                        merged["enabled"] = false;
                    continue;
                }

                merged[name] = value?.DeepClone();
                if (name == "channel" && ReferenceEquals(layer, teamLayer))
                    layerChannel = value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            }
        }

        var s = merged.Deserialize<ReviewStatsTeamDigestSettings>(Json) ?? new ReviewStatsTeamDigestSettings();
        var channel = layerChannel
                      ?? s.Channels?.FirstOrDefault(c => string.Equals(ReviewTriggerSnapshot.NormalizeTeam(c.Key), team, StringComparison.Ordinal)).Value
                      ?? s.Channel;
        return new TeamConfig(
            s.Enabled ?? true,
            ScheduleOf(Daily, s.Daily, defaultOn: true, "Mon-Fri", [Volume, Speed, Cost]),
            ScheduleOf(Weekly, s.Weekly, defaultOn: true, "Mon", TeamSections),
            string.IsNullOrWhiteSpace(s.TimeZone) ? "UTC" : s.TimeZone.Trim(),
            string.IsNullOrWhiteSpace(channel) ? null : channel.Trim(),
            PeopleMode(s.People),
            Math.Clamp(s.WaitingHours ?? 8, 0, 24 * 30),
            Clean(instance?.ExcludeAuthors));
    }

    /// <summary>The personal digests' settings (the instance's only; a person's own time zone and opt-in are their Inbox preferences).</summary>
    public static PersonalConfig ForPersonal(ReviewStatsDigestsSettings? instance)
    {
        var s = instance?.Personal ?? new ReviewStatsPersonalDigestSettings();
        return new PersonalConfig(
            s.Enabled ?? true,
            ScheduleOf(Daily, s.Daily, defaultOn: false, "Mon-Fri", [Volume, Speed, Cost]),
            ScheduleOf(Weekly, s.Weekly, defaultOn: true, "Mon", PersonalSections),
            s.OptIn ?? true,
            string.IsNullOrWhiteSpace(s.TimeZone) ? "UTC" : s.TimeZone.Trim(),
            Clean(instance?.ExcludeAuthors));
    }

    private static Schedule ScheduleOf(string period, ReviewStatsDigestScheduleSettings? s, bool defaultOn, string days, IReadOnlyList<string> sections)
    {
        var slots = ReviewChasers.ForPersonal(new ReviewChasersSettings
        {
            Personal = new ReviewChaserSettings { Times = s?.Times is { Count: > 0 } times ? times : ["09:00"], Days = s?.Days ?? days },
        });
        var chosen = s?.Sections is { Count: > 0 } list
            ? list.Select(x => x.Trim().ToLowerInvariant()).Where(x => TeamSections.Contains(x) || x == Handled).Distinct().ToList()
            : sections.ToList();
        return new Schedule(period, s?.Enabled ?? (s is not null || defaultOn), slots, chosen, s?.CostCapUsd);
    }

    private static string PeopleMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        PeopleAlways => PeopleAlways,
        PeopleNever => PeopleNever,
        _ => PeopleWeekly,
    };

    private static List<string> Clean(List<string>? values) =>
        values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim().TrimStart('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

    /// <summary>The configuration problems of <c>Review:Policy:StatsDigests</c>, one line each, named by key.</summary>
    public static IEnumerable<string> Problems(string root, ReviewStatsDigestsSettings? digests)
    {
        if (digests is null)
            yield break;
        var schedules = new List<(string At, ReviewStatsDigestScheduleSettings? Schedule, IReadOnlyList<string> Allowed)>
        {
            ($"{root}:Team:Daily", digests.Team?.Daily, TeamSections),
            ($"{root}:Team:Weekly", digests.Team?.Weekly, TeamSections),
            ($"{root}:Personal:Daily", digests.Personal?.Daily, PersonalSections),
            ($"{root}:Personal:Weekly", digests.Personal?.Weekly, PersonalSections),
        };
        foreach (var (at, schedule, allowed) in schedules)
        {
            if (schedule is null)
                continue;
            foreach (var time in schedule.Times ?? [])
            {
                if (!ReviewChasers.TryTime(time, out _))
                    yield return $"{at}:Times: '{time}' is not a time of day (HH:mm, for example 09:00).";
            }

            if (schedule.Days is { } days && !ReviewChasers.TryDays(days, out _))
                yield return $"{at}:Days: '{days}' is not a set of days (Mon-Fri, Daily, or names such as Mon,Wed,Fri).";
            foreach (var section in schedule.Sections ?? [])
            {
                if (!allowed.Contains(section.Trim().ToLowerInvariant()))
                    yield return $"{at}:Sections: '{section}' is not one of {string.Join(", ", allowed)}.";
            }

            if (schedule.CostCapUsd is < 0)
                yield return $"{at}:CostCapUsd: {schedule.CostCapUsd} is below 0.";
        }

        foreach (var (at, zone) in new[] { ($"{root}:Team:TimeZone", digests.Team?.TimeZone), ($"{root}:Personal:TimeZone", digests.Personal?.TimeZone) })
        {
            if (!string.IsNullOrWhiteSpace(zone) && !ScheduleRecurrence.TryGetTimeZone(zone, out _))
                yield return $"{at}: '{zone}' is not a known time zone (an IANA name such as Europe/London).";
        }

        if (digests.Team is { } team)
        {
            if (team.Channel is { } channel && !ChannelShape.IsMatch(channel.Trim()))
                yield return $"{root}:Team:Channel: '{channel}' is not provider:conversationId (for example slack:C0123ABC).";
            foreach (var (key, value) in team.Channels ?? [])
            {
                if (ReviewTriggerSnapshot.NormalizeTeam(key) is null)
                    yield return $"{root}:Team:Channels: '{key}' is not a team (org/team).";
                if (!ChannelShape.IsMatch(value?.Trim() ?? ""))
                    yield return $"{root}:Team:Channels:{key}: '{value}' is not provider:conversationId.";
            }

            if (team.People is { } people && people.Trim().ToLowerInvariant() is not (PeopleWeekly or PeopleAlways or PeopleNever))
                yield return $"{root}:Team:People: '{people}' is not weekly, always or never.";
            if (team.WaitingHours is < 0 or > 720)
                yield return $"{root}:Team:WaitingHours: {team.WaitingHours} is outside 0 to 720.";
        }
    }

    // ---- the numbers ----

    /// <summary>What a period's numbers are computed over, besides its runs and data.</summary>
    public sealed record Scope(string Kind, string Target, double WaitingHours, decimal? CapUsd, IReadOnlyList<string> ExcludeAuthors,
        IReadOnlyList<ReviewCostReport.Run>? TeamRuns = null, string? PersonTeam = null);

    /// <summary>A person, not a bot or a service actor (<c>system:*</c>).</summary>
    public static bool IsPerson(string? login) =>
        !string.IsNullOrWhiteSpace(login) && !ReviewCostReport.IsBot(login) && !login.StartsWith("system:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a gate waits on a person (every gate kind but a learn proposal).</summary>
    public static bool IsHumanGate(ReviewGateKind kind) => kind != ReviewGateKind.LearnProposal;

    /// <summary>An explicitly assigned gate belongs to that team. Otherwise each owner and the layer team sees the activity once.</summary>
    public static IEnumerable<string> TeamsOf(IReadOnlyList<string> owners, string? layerTeam, string? gateTeam = null)
    {
        if (gateTeam is not null && ReviewTriggerSnapshot.NormalizeTeam(gateTeam) is { } assigned)
            return [assigned];
        return owners.Append(layerTeam).OfType<string>().Select(ReviewTriggerSnapshot.NormalizeTeam).OfType<string>().Distinct(StringComparer.Ordinal);
    }

    /// <summary>Whether <paramref name="login"/> is left out by an <c>ExcludeAuthors</c> glob.</summary>
    public static bool Excluded(IReadOnlyList<string> excludeAuthors, string login) => excludeAuthors.Any(glob => ReviewChasers.Matches(glob, login));

    /// <summary>
    /// The numbers of <paramref name="since"/> .. <paramref name="until"/>: <paramref name="runs"/> are the period's runs already narrowed to
    /// the team or person (the cost report's), <paramref name="data"/> holds their findings and times and every gate open in the period.
    /// </summary>
    public static ReviewStatsNumbersDto Numbers(Scope scope, IReadOnlyList<ReviewCostReport.Run> runs, ReviewStatsData data, DateTime since,
        DateTime until)
    {
        var ids = runs.Select(r => r.Dto.RunId).ToHashSet();
        var times = data.Runs.Where(r => ids.Contains(r.RunId)).ToDictionary(r => r.RunId);
        var findings = data.Findings.Where(f => ids.Contains(f.RunId)).ToList();
        var own = findings.Where(f => !f.External).ToList();
        var person = scope.Kind == PersonalKind ? scope.Target : null;
        bool Mine(ReviewStatsGateRow g) => !Excluded(scope.ExcludeAuthors, g.AuthorLogin) && (person is null
            ? TeamsOf(g.OwnerTeams, g.LayerTeam, g.TeamKey).Contains(scope.Target, StringComparer.Ordinal)
            : string.Equals(g.AuthorLogin, person, StringComparison.OrdinalIgnoreCase));
        var gates = data.Gates.Where(g => IsHumanGate(g.Kind)).ToList();
        var waitsOn = gates.Where(Mine).ToList();

        // Volume.
        var perPr = runs.Select(r => r.Dto.Rounds).ToList();
        var approvals = runs.Select(r => Approval(r, gates, times, until)).ToList();
        var approved = approvals.Count(a => a.At is not null);
        var byPeople = approvals.Count(a => a.At is not null && a.ByPerson);
        var volume = new ReviewStatsVolumeDto(runs.Count, runs.Sum(r => r.Dto.Rounds), ReviewCostReport.Median(perPr), Percentile(perPr.Select(v => (double)v), 0.9) ?? 0,
            approved, approved - byPeople, byPeople, approved == 0 ? 0 : Math.Round((double)(approved - byPeople) / approved, 3));

        // Speed.
        var firstReview = runs.Select(r => times.GetValueOrDefault(r.Dto.RunId)?.FirstReviewAt is { } at && at <= until ? (at - r.Dto.StartedAt).TotalHours : (double?)null)
            .OfType<double>().ToList();
        var toApproval = runs.Zip(approvals).Select(p => times.GetValueOrDefault(p.First.Dto.RunId)?.FirstReviewAt is { } first && p.Second.At is { } at
            ? Math.Max(0, (at - first).TotalHours) : (double?)null).OfType<double>().ToList();
        // A decision, not just a DecidedAt: a push's supersede, a run close and a settled dispute close a gate with none (Review f93836fc D-2).
        var decided = waitsOn.Where(g => g.Decision is not null && g.DecidedAt is { } at && at >= since && at < until).ToList();
        var waits = decided.Select(g => ReviewService.WorkingMinutes(g.OpenedAt, g.DecidedAt!.Value)).ToList();
        var waitingNow = waitsOn.Where(g => g.OpenedAt < until && (g.DecidedAt is null || g.DecidedAt >= until))
            .Select(g => (Gate: g, Minutes: ReviewService.WorkingMinutes(g.OpenedAt, until))).ToList();
        var sla = ReviewService.SlaBreachWorkingMinutes;
        var waiting = waitingNow.Where(w => w.Minutes > scope.WaitingHours * 60)
            .GroupBy(w => w.Gate.RunId).Select(g => g.MaxBy(w => w.Minutes))
            .OrderByDescending(w => w.Minutes).ThenBy(w => w.Gate.RunId)
            .Select(w => new ReviewStatsWaitingDto(w.Gate.RunId, w.Gate.Repo, w.Gate.PrNumber, w.Gate.Title, GateName(w.Gate.Kind),
                Math.Round(w.Minutes / 60.0, 1), w.Gate.Url))
            .ToList();
        var speed = new ReviewStatsSpeedDto(Round1(Percentile(firstReview, 0.5)), Round1(Percentile(firstReview, 0.9)), Round1(Percentile(toApproval, 0.5)),
            Round1(Percentile(toApproval, 0.9)), decided.Count, Round1(Percentile(waits.Select(m => m / 60.0), 0.5)), sla / 60.0,
            waits.Count(m => m > sla) + waitingNow.Count(w => w.Minutes > sla), scope.WaitingHours, waiting.Count, waiting.Take(5).ToList());

        // Quality.
        int Status(ReviewFindingStatus status) => own.Count(f => f.Status == status);
        double Share(int count) => own.Count == 0 ? 0 : Math.Round((double)count / own.Count, 3);
        var (fixedCount, deferred, dismissed, disputed) = (Status(ReviewFindingStatus.Fixed), Status(ReviewFindingStatus.Deferred),
            Status(ReviewFindingStatus.Dismissed), Status(ReviewFindingStatus.Disputed));
        var quality = new ReviewStatsQualityDto(own.Count,
            Enum.GetValues<ReviewSeverity>().Reverse().Select(s => new ReviewStatsCountDto(s.ToString().ToLowerInvariant(), own.Count(f => f.Severity == s)))
                .Where(c => c.Count > 0).ToList(),
            fixedCount, deferred, dismissed, disputed, Share(fixedCount), Share(deferred), Share(dismissed), Share(disputed),
            findings.Count(f => f.External && f.CheckId is { } check && check.StartsWith(ReviewThreadSync.ExternalCheckPrefix, StringComparison.Ordinal)
                && IsPerson(check[ReviewThreadSync.ExternalCheckPrefix.Length..].Trim().TrimStart('@'))), times.Values.Sum(t => t.VerifierDrops));

        // Cost: the runs' stored costs, as the cost report's rows.
        var row = ReviewCostReport.Row(ReviewCostReport.TotalKey, runs, withRuns: false);
        var cost = new ReviewStatsCostDto(row.CostUsd, row.CostPerPr, row.CostPerRound,
            runs.Where(r => r.Dto.CostUsd > 0).OrderByDescending(r => r.Dto.CostUsd).ThenBy(r => r.Dto.RunId).Take(TopN)
                .Select(r => new ReviewStatsPrDto(r.Dto.RunId, r.Dto.Repo, r.Dto.PrNumber, r.Dto.Title, r.Dto.Author, r.Dto.CostUsd, r.Dto.Url)).ToList(),
            scope.CapUsd, scope.CapUsd is > 0 and var cap ? Math.Round((double)(row.CostUsd / cap), 3) : null);

        // Hot spots.
        var repoOf = runs.ToDictionary(r => r.Dto.RunId, r => r.Dto.Repo);
        var checks = own.Where(f => !string.IsNullOrWhiteSpace(f.CheckId)).GroupBy(f => f.CheckId!, StringComparer.Ordinal)
            .Select(g =>
            {
                var (positive, negative) = ReviewReactions.Count(g.Select(f => f.ReactionsJson));
                return new ReviewStatsCheckDto(g.Key, g.Count(), g.Count(f => f.Status == ReviewFindingStatus.Dismissed),
                    Math.Round((double)g.Count(f => f.Status == ReviewFindingStatus.Dismissed) / g.Count(), 3), positive, negative,
                    ReviewReactions.Precision(positive, negative));
            }).ToList();
        var hotspots = new ReviewStatsHotspotsDto(
            Top(own.GroupBy(f => repoOf[f.RunId], StringComparer.OrdinalIgnoreCase).Select(g => new ReviewStatsCountDto(g.Key, g.Count()))),
            Top(checks.Select(c => new ReviewStatsCountDto(c.CheckId, c.Findings))),
            checks.Where(c => c.Findings >= NoisyMinFindings && c.DismissalRate >= NoisyDismissalRate)
                .OrderByDescending(c => c.DismissalRate).ThenByDescending(c => c.Findings).ThenBy(c => c.CheckId, StringComparer.Ordinal).Take(TopN).ToList())
        {
            NoisyByReactions = checks.Where(c => c.ReactionsNegative >= NoisyMinNegativeReactions && c.ReactionPrecision < NoisyReactionPrecision)
                .OrderBy(c => c.ReactionPrecision).ThenByDescending(c => c.ReactionsNegative).ThenBy(c => c.CheckId, StringComparer.Ordinal).Take(TopN).ToList(),
        };

        // People: who decided the team's gates in the period, and the authors with many rounds per PR.
        var deciders = decided.Where(g => IsPerson(g.DecidedBy)).ToList();
        var people = new ReviewStatsPeopleDto(
            Persons(deciders.Where(g => g.Decision == ReviewGateDecision.Approve)),
            Persons(deciders),
            runs.GroupBy(r => r.Dto.Author, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ReviewStatsAuthorRoundsDto(g.Key, g.Count(), ReviewCostReport.Median(g.Select(r => r.Dto.Rounds).ToList())))
                .Where(a => a.PullRequests >= ManyRoundsMinPrs && a.RoundsPerPrMedian >= ManyRoundsMedian)
                .OrderByDescending(a => a.RoundsPerPrMedian).ThenByDescending(a => a.PullRequests).ThenBy(a => a.Login, StringComparer.OrdinalIgnoreCase)
                .Take(TopN).ToList());

        ReviewStatsHandledDto? handled = null;
        if (person is not null)
        {
            var mine = gates.Where(g => g.Decision is not null && string.Equals(g.DecidedBy, person, StringComparison.OrdinalIgnoreCase) && g.DecidedAt is { } at && at >= since && at < until)
                .ToList();
            var team = scope.TeamRuns ?? [];
            handled = new ReviewStatsHandledDto(mine.Count, mine.Count(g => g.Decision == ReviewGateDecision.Approve),
                Round1(Percentile(mine.Select(g => ReviewService.WorkingMinutes(g.OpenedAt, g.DecidedAt!.Value) / 60.0), 0.5)), scope.PersonTeam,
                team.Count == 0 ? null : ReviewCostReport.Median(team.Select(r => r.Dto.Rounds).ToList()),
                team.Count == 0 ? null : MedianCost(team.Select(r => r.Dto.CostUsd).ToList()));
        }

        return new ReviewStatsNumbersDto(since, until, volume, speed, quality, cost, hotspots, people, handled);
    }

    /// <summary>When and by whom a run was approved by <paramref name="until"/>: a person's approving gate wins over the bot's approval.</summary>
    private static (DateTime? At, bool ByPerson) Approval(ReviewCostReport.Run run, IReadOnlyList<ReviewStatsGateRow> gates,
        IReadOnlyDictionary<Guid, ReviewStatsRunRow> times, DateTime until)
    {
        var person = gates.Where(g => g.RunId == run.Dto.RunId && g.Kind is ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate
                                      && g.Decision == ReviewGateDecision.Approve && IsPerson(g.DecidedBy) && g.DecidedAt is { } at && at <= until)
            .Min(g => g.DecidedAt);
        if (person is not null)
            return (person, true);
        return times.GetValueOrDefault(run.Dto.RunId)?.BotApprovedAt is { } bot && bot <= until ? (bot, false) : (null, false);
    }

    private static IReadOnlyList<ReviewStatsPersonDto> Persons(IEnumerable<ReviewStatsGateRow> gates) =>
        gates.GroupBy(g => g.DecidedBy!.TrimStart('@'), StringComparer.OrdinalIgnoreCase)
            .Select(g => new ReviewStatsPersonDto(g.Key, g.Count(),
                Round1(Percentile(g.Select(x => ReviewService.WorkingMinutes(x.OpenedAt, x.DecidedAt!.Value) / 60.0), 0.5))))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Login, StringComparer.OrdinalIgnoreCase).Take(TopN).ToList();

    private static IReadOnlyList<ReviewStatsCountDto> Top(IEnumerable<ReviewStatsCountDto> counts) =>
        counts.OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.OrdinalIgnoreCase).Take(TopN).ToList();

    /// <summary>The nearest-rank percentile (0.5 is the median of an odd count, the lower middle of an even one); null when empty.</summary>
    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return null;
        if (Math.Abs(p - 0.5) < 1e-9)
            return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    private static decimal MedianCost(IReadOnlyList<decimal> values)
    {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : Math.Round((sorted[mid - 1] + sorted[mid]) / 2, 6);
    }

    private static double? Round1(double? value) => value is { } v ? Math.Round(v, 1, MidpointRounding.AwayFromZero) : null;

    private static string GateName(ReviewGateKind kind) => kind switch
    {
        ReviewGateKind.ApprovalGate => "approval",
        ReviewGateKind.ReviewGate => "human review",
        ReviewGateKind.MergeGate => "merge",
        ReviewGateKind.DisputedFindings => "disputed findings",
        _ => kind.ToString(),
    };

    // ---- the trend ----

    /// <summary>
    /// GitHub #298: the period cut into the trend's buckets: 4 hours up to two days, a day up to 45 days, else a week; the last bucket ends at
    /// <paramref name="until"/> and may be shorter.
    /// </summary>
    public static IReadOnlyList<(DateTime Since, DateTime Until)> Buckets(DateTime since, DateTime until)
    {
        var length = until - since;
        var step = length <= TimeSpan.FromDays(2) ? TimeSpan.FromHours(4) : length <= TimeSpan.FromDays(45) ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7);
        var buckets = new List<(DateTime, DateTime)>();
        for (var from = since; from < until; from += step)
            buckets.Add((from, from + step < until ? from + step : until));
        return buckets;
    }

    /// <summary>GitHub #298: a bucket's point from its numbers.</summary>
    public static ReviewStatsPointDto Point(ReviewStatsNumbersDto numbers) => new(numbers.Since, numbers.Until, numbers.Volume.PullRequests,
        numbers.Volume.Rounds, numbers.Quality.Findings, numbers.Cost.CostUsd, numbers.Speed.GatesDecided);

    // ---- the page link ----

    /// <summary>GitHub #298 (and #289): a person's profile page, which the personal digest links next to their stats page.</summary>
    public static string ProfileLink(string baseUrl, string login) => $"{baseUrl}/people/{Uri.EscapeDataString(login)}";

    /// <summary>The stats page of the team or person over the period (the URL carries the period, GitHub #265).</summary>
    public static string PageLink(string baseUrl, string kind, string target, DateTime since, DateTime until)
    {
        var path = kind == TeamKind
            ? $"/reviews/stats/teams/{string.Join('/', target.Split('/').Select(Uri.EscapeDataString))}"
            : $"/reviews/stats/people/{Uri.EscapeDataString(target)}";
        return $"{baseUrl}{path}?since={Uri.EscapeDataString(Iso(since))}&until={Uri.EscapeDataString(Iso(until))}";
    }

    public static string Iso(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---- the message ----

    /// <summary>
    /// The digest as it is sent: a heading with the period and the stats page link, then one line per section, each with the change from
    /// the previous period. The people section shows only where <paramref name="showPeople"/> allows it.
    /// </summary>
    public static string Render(ReviewStatsDto stats, string period, IReadOnlyList<string> sections, bool showPeople)
    {
        var (now, before) = (stats.Current, stats.Previous);
        var text = new StringBuilder();
        var span = period == Weekly ? "week" : "day";
        var who = stats.Kind == TeamKind ? stats.Target : "you";
        text.Append($"**Review stats for {who}, the {span} to {now.Until.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)} UTC** ([stats]({stats.Link}){(stats.Profile is { } profile ? $" · [profile]({profile})" : "")})");
        foreach (var section in sections)
        {
            var line = section switch
            {
                Volume => VolumeLine(now.Volume, before.Volume),
                Speed => SpeedLine(now.Speed, before.Speed, stats.Kind),
                Quality => QualityLine(now.Quality, before.Quality, stats.Kind),
                Cost => CostLine(now, before),
                Hotspots when stats.Kind == TeamKind => HotspotsLine(now.Hotspots, before.Hotspots),
                People when stats.Kind == TeamKind && showPeople => PeopleLine(now.People, before.People),
                Handled when now.Handled is { } handled => HandledLine(handled, now, before),
                _ => null,
            };
            if (line is not null)
                text.Append('\n').Append(line);
        }

        if (stats.Truncated)
            text.Append("\n(More runs than the report reads: the numbers cover the newest ones.)");
        return text.ToString();
    }

    private static string VolumeLine(ReviewStatsVolumeDto v, ReviewStatsVolumeDto p)
    {
        var comparable = v.PullRequests > 0 && p.PullRequests > 0;
        var line = $"**Volume:** {Plural(v.PullRequests, "PR")}{Delta(v.PullRequests, p.PullRequests)} reviewed, {Plural(v.Rounds, "round")}{Delta(v.Rounds, p.Rounds)}, " +
                   $"{Num(v.RoundsPerPrMedian)} rounds/PR median{Delta(v.RoundsPerPrMedian, comparable ? p.RoundsPerPrMedian : null)} " +
                   $"(p90 {Num(v.RoundsPerPrP90)}{Delta(v.RoundsPerPrP90, comparable ? p.RoundsPerPrP90 : null)})";
        if (v.Approved > 0 || p.Approved > 0)
        {
            line += $"; approved {v.Approved}{Delta(v.Approved, p.Approved)}: {v.ApprovedByBot} by the bot{Delta(v.ApprovedByBot, p.ApprovedByBot)}";
            if (v.Approved > 0)
                line += $" ({Pct(v.BotApprovalShare)}{Points(v.BotApprovalShare, p.Approved > 0 ? p.BotApprovalShare : null, inline: true)})";
            line += $", {v.ApprovedByPeople} by people{Delta(v.ApprovedByPeople, p.ApprovedByPeople)}";
        }
        return line;
    }

    private static string SpeedLine(ReviewStatsSpeedDto s, ReviewStatsSpeedDto p, string kind)
    {
        var parts = new List<string>();
        string P90(double? value, double? previous) => value is { } hours ? $" (p90 {Hours(hours)}{Delta(hours, previous, "h")})" : "";
        if (s.FirstReviewHoursMedian is { } first)
            parts.Add($"first review {Hours(first)} median{Delta(first, p.FirstReviewHoursMedian, "h")}{P90(s.FirstReviewHoursP90, p.FirstReviewHoursP90)}");
        if (s.ApprovalHoursMedian is { } approval)
            parts.Add($"{(kind == TeamKind ? "first review to approval" : "your PRs waited for approval")} {Hours(approval)} median" +
                      $"{Delta(approval, p.ApprovalHoursMedian, "h")}{P90(s.ApprovalHoursP90, p.ApprovalHoursP90)}");
        if (s.GatesDecided > 0 || p.GatesDecided > 0)
        {
            var wait = s.GateWaitWorkingHoursMedian is { } median ? $" after {Hours(median)} working median{Delta(median, p.GateWaitWorkingHoursMedian, "h")}" : "";
            parts.Add($"{Plural(s.GatesDecided, "human gate")}{Delta(s.GatesDecided, p.GatesDecided)} decided{wait}");
        }
        parts.Add($"{s.SlaBreaches} over the {Num(s.SlaWorkingHours)}h SLA{Delta(s.SlaBreaches, p.SlaBreaches)}");
        parts.Add($"{Plural(s.WaitingAtEnd, "PR")} waiting over {Num(s.WaitingHours)} working hours now{Delta(s.WaitingAtEnd, p.WaitingAtEnd)}");
        return "**Speed:** " + string.Join("; ", parts);
    }

    private static string QualityLine(ReviewStatsQualityDto q, ReviewStatsQualityDto p, string kind)
    {
        var line = $"**Quality:** {Plural(q.Findings, "finding")}{Delta(q.Findings, p.Findings)}{(kind == PersonalKind ? " received" : "")}";
        if (q.BySeverity.Count > 0)
            line += $" ({string.Join(", ", q.BySeverity.Select(c => $"{c.Count} {c.Key}{Delta(c.Count, p.BySeverity.FirstOrDefault(b => b.Key == c.Key)?.Count ?? 0)}"))})";
        if (q.Findings > 0)
        {
            string Share(string name, double value, double before) => $"{Pct(value)} {name}{Points(value, p.Findings > 0 ? before : null)}";
            line += $"; {Share("fixed", q.FixedShare, p.FixedShare)} ({q.Fixed}{Delta(q.Fixed, p.Fixed, inline: true)}), " +
                    $"{Share("deferred", q.DeferredShare, p.DeferredShare)}, {Share("dismissed", q.DismissedShare, p.DismissedShare)}, " +
                    Share("disputed", q.DisputedShare, p.DisputedShare);
        }
        if (q.MissedByAntiphon > 0 || p.MissedByAntiphon > 0)
            line += $"; {q.MissedByAntiphon} raised by people that Antiphon missed{Delta(q.MissedByAntiphon, p.MissedByAntiphon)}";
        if (q.VerifierDrops > 0 || p.VerifierDrops > 0)
            line += $"; {q.VerifierDrops} dropped by the verifier{Delta(q.VerifierDrops, p.VerifierDrops)}";
        return line;
    }

    private static string CostLine(ReviewStatsNumbersDto now, ReviewStatsNumbersDto before)
    {
        var (c, p) = (now.Cost, before.Cost);
        var line = $"**Cost:** {Money(c.CostUsd)}{MoneyDelta(c.CostUsd, p.CostUsd)}, {Money(c.CostPerPr)}/PR{PerPrDelta(now, before)}, " +
                   $"{Money(c.CostPerRound)}/round{MoneyDelta(c.CostPerRound, now.Volume.Rounds > 0 && before.Volume.Rounds > 0 ? p.CostPerRound : null)}";
        if (c.TopPrs.Count > 0)
        {
            string TopPr(ReviewStatsPrDto pr)
            {
                var prior = p.TopPrs.FirstOrDefault(b => pr.PrNumber is { } number
                    ? b.PrNumber == number && string.Equals(b.Repo, pr.Repo, StringComparison.OrdinalIgnoreCase) : b.RunId == pr.RunId);
                return $"{Ref(pr.Repo, pr.PrNumber)} {Money(pr.CostUsd)}{MoneyDelta(pr.CostUsd, prior?.CostUsd)}";
            }
            line += $"; most: {string.Join(", ", c.TopPrs.Select(TopPr))}";
        }
        if (c.CapUsd is { } cap)
            line += c.CapShare is { } share
                ? $"; {Pct(share)} of the {Money(cap)} cap{Points(share, p.CapShare)}"
                : $"; {Money(c.CostUsd)} spent against the {Money(cap)} cap";
        return line;
    }

    private static string PerPrDelta(ReviewStatsNumbersDto now, ReviewStatsNumbersDto before) =>
        MoneyDelta(now.Cost.CostPerPr, now.Volume.PullRequests > 0 && before.Volume.PullRequests > 0 ? before.Cost.CostPerPr : null);

    private static string? HotspotsLine(ReviewStatsHotspotsDto h, ReviewStatsHotspotsDto p)
    {
        var parts = new List<string>();
        static string Counts(IReadOnlyList<ReviewStatsCountDto> rows, IReadOnlyList<ReviewStatsCountDto> prior, StringComparison comparison) =>
            string.Join(", ", rows.Select(r => $"{r.Key} ({r.Count}{Delta(r.Count, prior.FirstOrDefault(b => string.Equals(b.Key, r.Key, comparison))?.Count, inline: true)})"));
        if (h.Repos.Count > 0)
            parts.Add($"repos {Counts(h.Repos, p.Repos, StringComparison.OrdinalIgnoreCase)}");
        if (h.Checks.Count > 0)
            parts.Add($"checks {Counts(h.Checks, p.Checks, StringComparison.Ordinal)}");
        if (h.OftenDismissed.Count > 0)
        {
            string Dismissals(ReviewStatsCheckDto c)
            {
                var prior = p.OftenDismissed.FirstOrDefault(b => b.CheckId == c.CheckId);
                return $"{c.CheckId} ({c.Dismissed}{Delta(c.Dismissed, prior?.Dismissed)} of {c.Findings}{Delta(c.Findings, prior?.Findings)})";
            }
            parts.Add($"often dismissed (tuning candidates): {string.Join(", ", h.OftenDismissed.Select(Dismissals))}");
        }
        if (h.NoisyByReactions.Count > 0)
            parts.Add("noisy by reactions: " + string.Join(", ", h.NoisyByReactions.Select(c =>
                $"{c.CheckId} ({c.ReactionsNegative} of {c.ReactionsPositive + c.ReactionsNegative} reactions negative)")));
        return parts.Count == 0 ? null : "**Hot spots:** " + string.Join("; ", parts);
    }

    private static string? PeopleLine(ReviewStatsPeopleDto people, ReviewStatsPeopleDto before)
    {
        string Person(ReviewStatsPersonDto person, bool pickup)
        {
            var previous = (pickup ? before.GatePickUps : before.TopApprovers)
                .FirstOrDefault(b => string.Equals(person.Login, b.Login, StringComparison.OrdinalIgnoreCase));
            var wait = pickup && person.MedianWorkingHours is { } hours
                ? $", {Hours(hours)} working median{Delta(hours, previous?.MedianWorkingHours, "h")}" : "";
            return $"@{person.Login} ({person.Count}{Delta(person.Count, previous?.Count, inline: !pickup)}{wait})";
        }
        string Author(ReviewStatsAuthorRoundsDto author)
        {
            var previous = before.ManyRounds.FirstOrDefault(b => string.Equals(author.Login, b.Login, StringComparison.OrdinalIgnoreCase));
            return $"@{author.Login} ({Num(author.RoundsPerPrMedian)}{Delta(author.RoundsPerPrMedian, previous?.RoundsPerPrMedian)} over " +
                   $"{Plural(author.PullRequests, "PR")}{Delta(author.PullRequests, previous?.PullRequests)})";
        }

        var parts = new List<string>();
        if (people.TopApprovers.Count > 0)
            parts.Add($"top approvers {string.Join(", ", people.TopApprovers.Select(a => Person(a, false)))}");
        if (people.GatePickUps.Count > 0)
            parts.Add($"gate pick-ups {string.Join(", ", people.GatePickUps.Select(a => Person(a, true)))}");
        if (people.ManyRounds.Count > 0)
            parts.Add($"most rounds per PR {string.Join(", ", people.ManyRounds.Select(Author))}");
        return parts.Count == 0 ? null : "**People:** " + string.Join("; ", parts);
    }

    private static string HandledLine(ReviewStatsHandledDto h, ReviewStatsNumbersDto now, ReviewStatsNumbersDto before)
    {
        var p = before.Handled;
        var line = $"**Handled:** {Plural(h.Gates, "gate")}{Delta(h.Gates, p?.Gates)} decided ({h.Approvals} approved{Delta(h.Approvals, p?.Approvals)})";
        if (h.PickUpWorkingHoursMedian is { } pick)
            line += $", {Hours(pick)} working median from the gate opening{Delta(pick, p?.PickUpWorkingHoursMedian, "h")}";
        if (h.Team is { } team && h.TeamRoundsPerPrMedian is { } rounds && h.TeamCostPerPrMedian is { } cost && now.Volume.PullRequests > 0)
        {
            var prior = string.Equals(p?.Team, team, StringComparison.OrdinalIgnoreCase) ? p : null;
            line += $"; {team} median {Num(rounds)} rounds/PR{Delta(rounds, prior?.TeamRoundsPerPrMedian)} and " +
                    $"{Money(cost)}/PR{MoneyDelta(cost, prior?.TeamCostPerPrMedian)} (you: {Num(now.Volume.RoundsPerPrMedian)}" +
                    $"{Delta(now.Volume.RoundsPerPrMedian, before.Volume.PullRequests > 0 ? before.Volume.RoundsPerPrMedian : null)} and " +
                    $"{Money(now.Cost.CostPerPr)}{PerPrDelta(now, before)})";
        }
        return line;
    }

    private static string Ref(string repo, int? pr) => pr is { } n ? $"{repo}#{n}" : repo;

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string Num(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static string Hours(double hours) => Num(hours) + "h";

    private static string Pct(double share) => Math.Round(share * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Points(double share, double? before, bool inline = false) => Delta(share * 100, before * 100, " pp", inline);

    private static string Delta(double now, double? before, string unit = "", bool inline = false)
    {
        if (before is not { } b || Math.Round(now - b, 1) == 0)
            return "";
        var change = $"{(now > b ? "+" : "−")}{Num(Math.Abs(now - b))}{unit}";
        return inline ? ", " + change : $" ({change})";
    }

    private static string MoneyDelta(decimal now, decimal? before)
    {
        if (before is not { } b)
            return "";
        var change = Math.Round(now - b, 2, MidpointRounding.AwayFromZero);
        return change == 0 ? "" : $" ({(change > 0 ? "+" : "−")}{Money(Math.Abs(change))})";
    }
}
