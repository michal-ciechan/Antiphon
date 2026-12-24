using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Stats;

/// <summary>
/// GitHub #298: <c>GET /api/review-stats-digests/preview</c>: the stats digest that would go out at its next scheduled time, not sent: the
/// exact message, the numbers, where it would go and why it would not be sent (off, not opted in, an empty period).
/// </summary>
public sealed record ReviewStatsDigestPreviewDto(string Kind, string Period, string Target, bool On, string Text, ReviewStatsDto Stats,
    IReadOnlyList<string> SendsTo, bool WouldSend, string? Reason, DateTime? NextAt, DateTime? LastSentAt, string TimeZone);

/// <summary>GitHub #298: what one scheduled pass did for one stats digest: sent, empty or missed.</summary>
public sealed record ReviewStatsDigestTickResult(string Kind, string Period, string Target, string Outcome, DateTime Slot, IReadOnlyList<string> SentTo);

/// <summary>
/// GitHub #298: the review stats (a team's or a person's numbers over a period, against the previous period) and their scheduled digests.
/// The stats pages read them as the viewer (the runs they may read); the digests as the system, instance-wide. Each digest goes to the
/// team's channel or the person's linked chat accounts (as the GitHub #284 chasers deliver) with a <c>review.stats.digest</c> event.
/// </summary>
public sealed class ReviewStatsService(
    IReviewCostReportStore costs,
    IReviewStatsStore stats,
    IOptions<ReviewPolicySettings> policy,
    IOptions<ReviewSettings> settings,
    IReviewChaserStore state,
    IAskStore asks,
    TimeProvider time,
    ILogger<ReviewStatsService> logger,
    ReviewChaserService? delivery = null,
    IReviewPolicyStore? layers = null)
{
    public const int MaxDays = 92;

    /// <summary>A period loads at most this many runs (the cost report's cap); more marks the stats truncated.</summary>
    public const int MaxRuns = ReviewCostReportQuery.MaxRuns;

    /// <summary>The chaser state kinds of the stats digests (at most 16 characters).</summary>
    public static string StateKind(string kind, string period) => $"stats-{kind[0]}{period[0]}";

    // ---- the numbers ----

    /// <summary>A team's stats over <paramref name="since"/> .. <paramref name="until"/> and the period before, as <paramref name="scope"/> reads them.</summary>
    public async Task<ReviewStatsDto> TeamAsync(ReviewRunScope scope, string team, DateTime since, DateTime until, CancellationToken ct)
    {
        var key = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("A team is org/team.");
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var config = TeamConfig(key, stored) ?? ReviewStats.ForTeam(null, key, null, null);
        var window = await LoadAsync(scope, since, until, ct);
        return Build(window, ReviewStats.TeamKind, key, config.WaitingHours, CapFor(until - since, config.Daily, config.Weekly),
            config.ExcludeAuthors, members: null);
    }

    /// <summary>A person's stats over <paramref name="since"/> .. <paramref name="until"/> and the period before.</summary>
    public async Task<ReviewStatsDto> PersonalAsync(ReviewRunScope scope, string login, DateTime since, DateTime until, CancellationToken ct)
    {
        var who = login.Trim().TrimStart('@');
        if (who.Length == 0)
            throw new BadRequestException("A login is required.");
        var team = ReviewStats.ForTeam(policy.Value.StatsDigests, "", null, null);
        var personal = ReviewStats.ForPersonal(policy.Value.StatsDigests);
        var window = await LoadAsync(scope, since, until, ct);
        var members = ReviewCostReport.AuthorTeams(await costs.TeamMembersAsync(ct));
        return Build(window, ReviewStats.PersonalKind, who, team.WaitingHours, CapFor(until - since, personal.Daily, personal.Weekly),
            personal.ExcludeAuthors, members);
    }

    private static decimal? CapFor(TimeSpan length, ReviewStats.Schedule daily, ReviewStats.Schedule weekly) =>
        length == daily.Length ? daily.CapUsd : length == weekly.Length ? weekly.CapUsd : null;

    private sealed record Window(DateTime Since, DateTime Until, IReadOnlyList<ReviewCostReport.Run> Runs, ReviewStatsData Data,
        ILookup<string, Guid> RunsByTeam, bool Truncated);

    /// <summary>The runs of the period and the period before (one read), with their findings, times and the gates open in either.</summary>
    private async Task<Window> LoadAsync(ReviewRunScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        if (until <= since)
            throw new BadRequestException("until must be after since.");
        if (until - since > TimeSpan.FromDays(MaxDays))
            throw new BadRequestException($"A period is at most {MaxDays} days.");
        var previous = since - (until - since);
        var data = await costs.LoadAsync(scope, new ReviewCostQuery(previous, until, null, null, MaxRuns, ReviewRoundsPolicy.RouteBotRoundLimit), ct);
        var runs = ReviewCostReport.Runs(data, new Dictionary<string, string>(), ReviewCostReport.TeamByOwner, ReviewCostReportQuery.DefaultRapidMinutes,
            bots: true, team: null);
        var extra = await stats.LoadAsync(scope, runs.Select(r => r.Dto.RunId).ToList(), previous, until, ct);
        // #276 keeps one owner for additive cost totals. Digests include the run once for each interested team.
        var layersByRun = extra.Runs.ToDictionary(r => r.RunId, r => r.LayerTeam);
        var byTeam = data.Runs.SelectMany(r => ReviewStats.TeamsOf(r.OwnerTeams, layersByRun.GetValueOrDefault(r.RunId)),
            (run, team) => (team, run.RunId)).ToLookup(pair => pair.team, pair => pair.RunId);
        return new Window(since, until, runs, extra, byTeam, data.Truncated);
    }

    /// <summary>
    /// GitHub #358: each check's selection, spend, findings, outcomes and value over <paramref name="since"/> .. <paramref name="until"/>,
    /// with the period before for the trend; <paramref name="team"/> (org/team, the team stats' membership of a run) and
    /// <paramref name="repo"/> narrow the runs.
    /// </summary>
    public async Task<ReviewCheckValueDto> ChecksAsync(ReviewRunScope scope, string? team, string? repo, DateTime since, DateTime until,
        IReviewCheckValueStore checks, ReviewStatsCheckSettings flags, CancellationToken ct)
    {
        string? teamKey = null;
        if (!string.IsNullOrWhiteSpace(team))
            teamKey = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("team is org/team.");
        var window = await LoadAsync(scope, since, until, ct);
        var teamIds = teamKey is null ? null : window.RunsByTeam[teamKey].ToHashSet();
        var repoName = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        var kept = window.Runs.Where(r => (teamIds is null || teamIds.Contains(r.Dto.RunId))
                                          && (repoName is null || string.Equals(r.Dto.Repo, repoName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var current = kept.Where(r => r.Dto.StartedAt >= since && r.Dto.StartedAt < until).Select(r => r.Dto.RunId).ToHashSet();
        var previous = kept.Where(r => r.Dto.StartedAt < since).Select(r => r.Dto.RunId).ToHashSet();
        var data = await checks.LoadAsync(kept.Select(r => r.Dto.RunId).ToList(), ct);
        return ReviewCheckValue.Build(data, current, previous, flags, since, until, teamKey, repoName, window.Truncated);
    }

    /// <summary>GitHub #388: at most this many replies are read for one report; more marks it truncated.</summary>
    public const int MaxReplies = 5000;

    /// <summary>
    /// GitHub #388: the replies written over <paramref name="since"/> .. <paramref name="until"/>, per list of outcomes and first model: how many
    /// were below the bar, and how often the judge agreed. <paramref name="team"/> is the team stats' membership of a run.
    /// </summary>
    public async Task<ReviewReplyReadingsDto> RepliesAsync(ReviewRunScope scope, string? team, string? repo, DateTime since, DateTime until,
        IReviewReplyReadingStore replies, CancellationToken ct)
    {
        if (until <= since)
            throw new BadRequestException("until must be after since.");
        if (until - since > TimeSpan.FromDays(MaxDays))
            throw new BadRequestException($"A period is at most {MaxDays} days.");
        string? teamKey = null;
        if (!string.IsNullOrWhiteSpace(team))
            teamKey = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("team is org/team.");
        var repoName = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        var rows = await replies.RepliesAsync(scope, repoName, since, until, MaxReplies + 1, ct);
        var kept = rows.Take(MaxReplies).Where(r => teamKey is null || ReviewStats.TeamsOf(r.OwnerTeams, r.LayerTeam).Contains(teamKey));
        return new(since, until, teamKey, repoName, ReviewReplyReadingStats.Groups(kept), rows.Count > MaxReplies);
    }

    private ReviewStatsDto Build(Window window, string kind, string target, double waitingHours, decimal? capUsd, IReadOnlyList<string> exclude,
        IReadOnlyDictionary<string, string>? members)
    {
        var length = window.Until - window.Since;
        var previous = window.Since - length;
        var kept = window.Runs.Where(r => !ReviewStats.Excluded(exclude, r.Dto.Author)).ToList();
        var teamIds = kind == ReviewStats.TeamKind ? window.RunsByTeam[target].ToHashSet() : null;
        bool Ours(ReviewCostReport.Run r) => teamIds is not null
            ? teamIds.Contains(r.Dto.RunId)
            : string.Equals(r.Dto.Author, target, StringComparison.OrdinalIgnoreCase);
        var ours = kept.Where(Ours).ToList();
        string? personTeam = null;
        List<ReviewCostReport.Run>? teamRuns = null;
        if (members is not null)
        {
            personTeam = members.GetValueOrDefault(target);
            teamRuns = personTeam is null ? [] : kept.Where(r => members.GetValueOrDefault(r.Dto.Author) == personTeam).ToList();
        }

        ReviewStatsNumbersDto Numbers(DateTime from, DateTime to) =>
            ReviewStats.Numbers(new ReviewStats.Scope(kind, target, waitingHours, capUsd, exclude,
                    teamRuns?.Where(r => r.Dto.StartedAt >= from && r.Dto.StartedAt < to).ToList(), personTeam),
                ours.Where(r => r.Dto.StartedAt >= from && r.Dto.StartedAt < to).ToList(), window.Data, from, to);

        var baseUrl = settings.Value.PublicBaseUrl?.TrimEnd('/') ?? "";
        // GitHub #298: the period's trend for the page's charts, and the personal digest's profile link (#289).
        var series = ReviewStats.Buckets(window.Since, window.Until).Select(b => ReviewStats.Point(Numbers(b.Since, b.Until))).ToList();
        return new ReviewStatsDto(kind, target, Numbers(window.Since, window.Until), Numbers(previous, window.Since),
            ReviewStats.PageLink(baseUrl, kind, target, window.Since, window.Until), window.Truncated, series,
            kind == ReviewStats.PersonalKind ? ReviewStats.ProfileLink(baseUrl, target) : null);
    }

    private Task<IReadOnlyList<ReviewCostTeamMember>> TeamMembersAsync(CancellationToken ct) => costs.TeamMembersAsync(ct);

    // ---- the digests ----

    private sealed class Pass(ReviewStatsService service, DateTime now)
    {
        private readonly Dictionary<(DateTime, DateTime), Window> windows = [];
        private IReadOnlyDictionary<string, string>? members;

        public DateTime Now { get; } = now;

        public async Task<Window> WindowAsync(DateTime since, DateTime until, CancellationToken ct)
        {
            if (!windows.TryGetValue((since, until), out var window))
                windows[(since, until)] = window = await service.LoadAsync(ReviewRunScope.Instance, since, until, ct);
            return window;
        }

        public async Task<IReadOnlyDictionary<string, string>> MembersAsync(CancellationToken ct) =>
            members ??= ReviewCostReport.AuthorTeams(await service.TeamMembersAsync(ct));
    }

    /// <summary>One scheduled pass at <paramref name="nowUtc"/>: every due stats digest, sent and recorded.</summary>
    public async Task<IReadOnlyList<ReviewStatsDigestTickResult>> TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var instance = policy.Value.StatsDigests;
        if (instance is null && !stored.Any(l => Layer(l) is not null))
            return [];
        var pass = new Pass(this, nowUtc);
        var participants = await stats.ParticipantsAsync(nowUtc.AddDays(-8), nowUtc, ct);
        var results = new List<ReviewStatsDigestTickResult>();
        foreach (var team in Teams(participants, stored))
        {
            if (TeamConfig(team, stored) is not { Enabled: true } config)
                continue;
            foreach (var period in new[] { ReviewStats.Daily, ReviewStats.Weekly })
            {
                if (config.For(period) is { Enabled: true } schedule && await DueAsync(ReviewStats.TeamKind, period, team, schedule, config.TimeZone, pass, ct)
                        is { } due)
                    results.Add(due.Missed ? new(ReviewStats.TeamKind, period, team, "missed", due.Slot, [])
                        : await SendAsync(ReviewStats.TeamKind, period, team, schedule, due.Slot, config.Channel, config.People, config.WaitingHours,
                            config.ExcludeAuthors, pass, ct));
            }
        }

        var personal = ReviewStats.ForPersonal(instance);
        if (instance is not null && personal.Enabled)
        {
            var logins = participants.Authors.Concat(participants.Deciders).Select(l => l.Trim().TrimStart('@'))
                .Where(ReviewStats.IsPerson).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            foreach (var login in logins)
            {
                if (ReviewStats.Excluded(personal.ExcludeAuthors, login))
                    continue;
                var preference = await asks.FindPreferenceAsync(login, ct);
                if (OptOut(personal, preference) is not null)
                    continue;
                var target = login.ToLowerInvariant();
                foreach (var period in new[] { ReviewStats.Daily, ReviewStats.Weekly })
                {
                    if (personal.For(period) is { Enabled: true } schedule
                        && await DueAsync(ReviewStats.PersonalKind, period, target, schedule, preference?.TimeZone ?? personal.TimeZone, pass, ct) is { } due)
                        results.Add(due.Missed ? new(ReviewStats.PersonalKind, period, target, "missed", due.Slot, [])
                            : await SendAsync(ReviewStats.PersonalKind, period, target, schedule, due.Slot, null, ReviewStats.PeopleNever,
                                ReviewStats.ForTeam(instance, "", null, null).WaitingHours, personal.ExcludeAuthors, pass, ct));
                }
            }
        }

        return results;
    }

    /// <summary>The slot due now (its time is newer than the last considered); a slot past the grace is recorded, and returned, as missed.</summary>
    private async Task<(DateTime Slot, bool Missed)?> DueAsync(string kind, string period, string target, ReviewStats.Schedule schedule, string zoneId, Pass pass, CancellationToken ct)
    {
        var zone = ScheduleRecurrence.TryGetTimeZone(zoneId, out var found) ? found : TimeZoneInfo.Utc;
        if (ReviewChasers.LatestSlot(schedule.Slots, zone, pass.Now) is not { } slot)
            return null;
        var stateKind = StateKind(kind, period);
        var current = await state.FindAsync(stateKind, target, ct);
        if (current?.LastSlotAt is { } last && last >= slot)
            return null;
        if (pass.Now - slot > ReviewChasers.Grace)
        {
            await state.SaveAsync(new ReviewChaserState
            {
                Kind = stateKind, Target = target, LastSlotAt = slot, LastSentAt = current?.LastSentAt, LastHash = current?.LastHash,
                LastCount = current?.LastCount ?? 0, UpdatedAt = pass.Now,
            }, null, ct);
            logger.LogInformation("Review stats digest {Kind} {Period} {Target}: the {Slot:u} slot was missed", kind, period, target, slot);
            return (slot, true);
        }

        return (slot, false);
    }

    private async Task<ReviewStatsDigestTickResult> SendAsync(string kind, string period, string target, ReviewStats.Schedule schedule, DateTime slot,
        string? channel, string people, double waitingHours, IReadOnlyList<string> exclude, Pass pass, CancellationToken ct)
    {
        var window = await pass.WindowAsync(slot - schedule.Length, slot, ct);
        var numbers = Build(window, kind, target, waitingHours, schedule.CapUsd, exclude,
            kind == ReviewStats.PersonalKind ? await pass.MembersAsync(ct) : null);
        var stateKind = StateKind(kind, period);
        var current = await state.FindAsync(stateKind, target, ct);
        var next = new ReviewChaserState
        {
            Kind = stateKind, Target = target, LastSlotAt = slot, LastSentAt = current?.LastSentAt, LastHash = current?.LastHash, LastCount = 0,
            UpdatedAt = pass.Now,
        };
        if (numbers.Current.Empty)
        {
            await state.SaveAsync(next, null, ct);
            return new(kind, period, target, "empty", slot, []);
        }

        var text = ReviewStats.Render(numbers, period, schedule.Sections, ShowPeople(people, period));
        var sentTo = delivery is null ? [] : await delivery.DeliverToAsync(kind, target, channel, text, ct);
        next.LastSentAt = pass.Now;
        next.LastCount = numbers.Current.Volume.PullRequests;
        await state.SaveAsync(next, Event(numbers, period, text, sentTo, pass.Now), ct, ReviewStats.DigestEvent);
        logger.LogInformation("Review stats digest {Kind} {Period} {Target}: {Count} PRs, sent to {SentTo}", kind, period, target,
            numbers.Current.Volume.PullRequests, sentTo.Count == 0 ? "no chat (event only)" : string.Join(", ", sentTo));
        return new(kind, period, target, "sent", slot, sentTo);
    }

    private static object Event(ReviewStatsDto stats, string period, string text, IReadOnlyList<string> sentTo, DateTime now) => new
    {
        kind = stats.Kind, period, target = stats.Target, at = now, since = stats.Current.Since, until = stats.Current.Until, link = stats.Link,
        current = stats.Current, previous = stats.Previous, truncated = stats.Truncated, text, sentTo,
    };

    private static bool ShowPeople(string people, string period) =>
        people == ReviewStats.PeopleAlways || people == ReviewStats.PeopleWeekly && period == ReviewStats.Weekly;

    /// <summary>Why a person gets no personal stats digest (null: they do): opted out, or not opted in where the instance asks for opt-in.</summary>
    private static string? OptOut(ReviewStats.PersonalConfig config, AskPreference? preference) =>
        preference?.StatsDigests == false ? "You opted out of the personal stats digest (Inbox preferences)."
        : config.OptIn && preference?.StatsDigests != true ? "The personal stats digest is opt-in (Review:Policy:StatsDigests:Personal:OptIn) and you have not opted in (Inbox preferences)."
        : null;

    // ---- preview ----

    /// <summary>The team's <paramref name="period"/> digest as it would go out at its next time (the numbers so far). <paramref name="team"/> is org/team.</summary>
    public async Task<ReviewStatsDigestPreviewDto> PreviewTeamAsync(string team, string? period, CancellationToken ct)
    {
        var key = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("A team is org/team.");
        var which = Period(period);
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var config = TeamConfig(key, stored);
        var off = config is null ? "Stats digests are off: Review:Policy:StatsDigests is not set, and no org or team layer sets statsDigests."
            : !config.Enabled ? "The team stats digests are off for this team."
            : !config.For(which).Enabled ? $"The team's {which} stats digest is off." : null;
        config ??= ReviewStats.ForTeam(null, key, null, null);
        var sendsTo = delivery is null ? [] : await delivery.DestinationsForAsync(ReviewStats.TeamKind, key, config.Channel, ct);
        return await PreviewAsync(ReviewStats.TeamKind, which, key, config.For(which), config.TimeZone, off, sendsTo, ShowPeople(config.People, which),
            config.WaitingHours, config.ExcludeAuthors, ct);
    }

    /// <summary>The person's <paramref name="period"/> digest as it would go out at its next time.</summary>
    public async Task<ReviewStatsDigestPreviewDto> PreviewPersonalAsync(string login, string? period, CancellationToken ct)
    {
        var which = Period(period);
        var target = login.Trim().TrimStart('@').ToLowerInvariant();
        var instance = policy.Value.StatsDigests;
        var config = ReviewStats.ForPersonal(instance);
        var preference = await asks.FindPreferenceAsync(target, ct);
        var off = instance is null ? "Stats digests are off: Review:Policy:StatsDigests is not set."
            : !config.Enabled ? "The personal stats digests are off (Review:Policy:StatsDigests:Personal:Enabled)."
            : !config.For(which).Enabled ? $"The {which} personal stats digest is off."
            : OptOut(config, preference)
              ?? (ReviewStats.Excluded(config.ExcludeAuthors, target) ? "Your PRs are excluded (ExcludeAuthors)." : null);
        var sendsTo = delivery is null ? [] : await delivery.DestinationsForAsync(ReviewStats.PersonalKind, target, null, ct);
        return await PreviewAsync(ReviewStats.PersonalKind, which, target, config.For(which), preference?.TimeZone ?? config.TimeZone, off, sendsTo,
            showPeople: false, ReviewStats.ForTeam(instance, "", null, null).WaitingHours, config.ExcludeAuthors, ct);
    }

    private async Task<ReviewStatsDigestPreviewDto> PreviewAsync(string kind, string period, string target, ReviewStats.Schedule schedule, string zoneId,
        string? off, IReadOnlyList<string> sendsTo, bool showPeople, double waitingHours, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var zone = ScheduleRecurrence.TryGetTimeZone(zoneId, out var found) ? found : TimeZoneInfo.Utc;
        // The next digest covers the period that ends at its time; with no next time (no days), the period that ends now.
        var next = ReviewChasers.NextSlot(schedule.Slots, zone, now);
        var until = next ?? now;
        var window = await LoadAsync(ReviewRunScope.Instance, until - schedule.Length, until, ct);
        var members = kind == ReviewStats.PersonalKind ? ReviewCostReport.AuthorTeams(await costs.TeamMembersAsync(ct)) : null;
        var numbers = Build(window, kind, target, waitingHours, schedule.CapUsd, exclude, members);
        var text = ReviewStats.Render(numbers, period, schedule.Sections, showPeople);
        var last = await state.FindAsync(StateKind(kind, period), target, ct);
        var reason = off ?? (numbers.Current.Empty ? "Nothing happened in the period so far: an empty period sends nothing." : null);
        var note = reason is null && sendsTo.Count == 0
            ? kind == ReviewStats.TeamKind
                ? "No chat channel is set for this team (Channel or Channels); only the review.stats.digest event carries it."
                : "No linked chat account (Inbox > Chat accounts); only the review.stats.digest event carries it."
            : null;
        return new ReviewStatsDigestPreviewDto(kind, period, target, off is null, text, numbers, sendsTo, reason is null, reason ?? note,
            off is null ? next : null, last?.LastSentAt, zone.Id);
    }

    private static string Period(string? period) => period?.Trim().ToLowerInvariant() switch
    {
        null or "" or ReviewStats.Weekly => ReviewStats.Weekly,
        ReviewStats.Daily => ReviewStats.Daily,
        _ => throw new BadRequestException("period must be daily or weekly."),
    };

    // ---- configuration ----

    /// <summary>Teams with runs or gate activity, a channel, or a layer that sets statsDigests.</summary>
    private IEnumerable<string> Teams(ReviewStatsParticipants participants, IReadOnlyList<ReviewPolicyLayer> stored) =>
        participants.Teams.SelectMany(t => ReviewStats.TeamsOf(t.OwnerTeams, t.LayerTeam, t.GateTeam))
            .Concat(policy.Value.StatsDigests?.Team?.Channels?.Keys.Select(ReviewTriggerSnapshot.NormalizeTeam) ?? [])
            .Concat(stored.Where(l => l.Scope == ReviewPolicyLayering.TeamLayer && Layer(l) is not null).Select(l => ReviewTriggerSnapshot.NormalizeTeam(l.Key)))
            .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>The team's settings, or null when stats digests are off for it (no instance setting and no layer of its org or team sets them).</summary>
    private ReviewStats.TeamConfig? TeamConfig(string team, IReadOnlyList<ReviewPolicyLayer> stored)
    {
        var org = team.Split('/')[0];
        var orgLayer = Layer(stored.FirstOrDefault(l => l.Scope == ReviewPolicyLayering.OrgLayer && string.Equals(l.Key, org, StringComparison.OrdinalIgnoreCase)));
        var teamLayer = Layer(stored.FirstOrDefault(l => l.Scope == ReviewPolicyLayering.TeamLayer
                                                         && string.Equals(ReviewTriggerSnapshot.NormalizeTeam(l.Key), team, StringComparison.Ordinal)));
        if (policy.Value.StatsDigests is null && orgLayer is null && teamLayer is null)
            return null;
        return ReviewStats.ForTeam(policy.Value.StatsDigests, team, orgLayer, teamLayer);
    }

    private JsonNode? Layer(ReviewPolicyLayer? layer)
    {
        if (layer is null)
            return null;
        try
        {
            return JsonNode.Parse(layer.PolicyJson) is JsonObject root
                ? root.FirstOrDefault(p => string.Equals(p.Key, "statsDigests", StringComparison.OrdinalIgnoreCase)).Value
                : null;
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger.LogWarning(ex, "The {Scope} layer {Key} does not hold readable JSON; its stats digests are skipped", layer.Scope, layer.Key);
            return null;
        }
    }
}

/// <summary>
/// GitHub #298: the stats pages' reads, as the viewer: the runs they may read (the runs list's scope). The period is <c>since</c> ..
/// <c>until</c> (until defaults to now), or the <c>days</c> (1 to 92, default 7) before <c>until</c>.
/// </summary>
public sealed class ReviewStatsQuery(ReviewReadScope reads, ReviewViewer viewer, ReviewStatsService service, TimeProvider time)
{
    public Task<ReviewStatsDto> TeamAsync(string team, int? days, DateTime? since, DateTime? until, CancellationToken ct)
    {
        var (from, to) = Period(days, since, until);
        return service.TeamAsync(reads.ScopeFor(viewer), team, from, to, ct);
    }

    /// <summary>GitHub #358: the per-check cost and value report.</summary>
    public Task<ReviewCheckValueDto> ChecksAsync(string? team, string? repo, int? days, DateTime? since, DateTime? until,
        IReviewCheckValueStore checks, ReviewStatsCheckSettings flags, CancellationToken ct)
    {
        var (from, to) = Period(days, since, until);
        return service.ChecksAsync(reads.ScopeFor(viewer), team, repo, from, to, checks, flags, ct);
    }

    /// <summary>GitHub #388: the reply bar's figures.</summary>
    public Task<ReviewReplyReadingsDto> RepliesAsync(string? team, string? repo, int? days, DateTime? since, DateTime? until,
        IReviewReplyReadingStore replies, CancellationToken ct)
    {
        var (from, to) = Period(days, since, until);
        return service.RepliesAsync(reads.ScopeFor(viewer), team, repo, from, to, replies, ct);
    }

    public Task<ReviewStatsDto> PersonalAsync(string login, int? days, DateTime? since, DateTime? until, CancellationToken ct)
    {
        var (from, to) = Period(days, since, until);
        var who = login.Trim().TrimStart('@') is { Length: > 0 } named && !named.Equals("me", StringComparison.OrdinalIgnoreCase) ? named : viewer.Login;
        return service.PersonalAsync(reads.ScopeFor(viewer), who, from, to, ct);
    }

    private (DateTime Since, DateTime Until) Period(int? days, DateTime? since, DateTime? until)
    {
        if (days is < 1 or > ReviewStatsService.MaxDays)
            throw new BadRequestException($"days must be between 1 and {ReviewStatsService.MaxDays}.");
        var to = until is { } u ? Utc(u) : time.GetUtcNow().UtcDateTime;
        var from = since is { } s ? Utc(s) : to.AddDays(-(days ?? 7));
        return (from, to);
    }

    private static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at, DateTimeKind.Utc);
}

/// <summary>GitHub #298: runs the review stats digests every five minutes (a slot goes out within 90 minutes of its time).</summary>
public sealed class ReviewStatsDigestScheduler(IServiceScopeFactory scopes, TimeProvider time, ILogger<ReviewStatsDigestScheduler> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = ReviewSystemViewer.CreateScope(scopes, "system:stats-digests");
                await scope.ServiceProvider.GetRequiredService<ReviewStatsService>().TickAsync(time.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A review stats digest pass failed; the next pass tries again");
            }

            try
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
