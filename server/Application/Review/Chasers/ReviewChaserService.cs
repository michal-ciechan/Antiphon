using System.Text.Json.Nodes;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Chasers;

/// <summary>GitHub #284: one PR in a digest, as the preview and the <c>review.digest.ready</c> event carry it.</summary>
public sealed record ReviewChaserItemDto(Guid RunId, string Repo, int? PrNumber, string Title, string Author, DateTime Since, double WaitingHours,
    string Action, string Link);

/// <summary>
/// GitHub #284: <c>GET /api/review-chasers/preview</c>: the digest the chaser would send now, without sending it: the exact message, its
/// items, the link, where it would go, and why it would not be sent (off, opted out, nothing to list, the same list sent recently).
/// GitHub #304 follow-up: <c>Because</c> names the key that switched the digest on or off (an instance setting, or which org or team layer).
/// </summary>
public sealed record ReviewChaserPreviewDto(string Kind, string Target, bool On, string Text, IReadOnlyList<ReviewChaserItemDto> Items, int Total,
    string Query, string Link, IReadOnlyList<string> SendsTo, bool WouldSend, string? Reason, DateTime? NextAt, DateTime? LastSentAt, string TimeZone,
    string? Because = null)
{
    /// <summary>GitHub #333: a team digest's sections, each with its query, link and items (the one default section when none is set).</summary>
    public IReadOnlyList<ReviewChaserSectionDto> Sections { get; init; } = [];

    /// <summary>
    /// GitHub #345: the chaser's resolved <c>MaxLines</c> (lines listed before "+N more"), so a renderer of its own can follow the layers.
    /// </summary>
    public int MaxLines { get; init; }

    /// <summary>GitHub #345: the chaser's resolved <c>QuietWhenEmpty</c>: true leaves an empty section out, false shows it as "none".</summary>
    public bool QuietWhenEmpty { get; init; }
}

/// <summary>
/// GitHub #333: one section of a team digest: its heading, query, link, items and why its query does not parse (null when it does).
/// GitHub #345: <see cref="MaxLines"/> is the section's resolved line limit (its own, else the chaser's).
/// </summary>
public sealed record ReviewChaserSectionDto(string Title, string Query, string Link, IReadOnlyList<ReviewChaserItemDto> Items, int Total, string? Problem,
    int MaxLines);

/// <summary>GitHub #284: what one scheduled pass did for one chaser: sent, empty, unchanged or missed.</summary>
/// <summary>GitHub #288: an author's nudge: who it went to (<c>@login</c> or the team), the chat destinations it reached, and when the next may go.</summary>
public sealed record ReviewNudgeResultDto(Guid GateId, string To, IReadOnlyList<string> SentTo, DateTime At, DateTime NextAt, string Text);

public sealed record ReviewChaserTickResult(string Kind, string Target, string Outcome, DateTime Slot, IReadOnlyList<string> SentTo);

/// <summary>
/// GitHub #284: the review chasers. Each pass reads the active runs once (as the system, instance-wide), works out which team and personal
/// digests are due (their latest scheduled time is newer than the last one considered and at most <see cref="ReviewChasers.Grace"/> ago),
/// and sends each to its chat channel or to the author's linked chat accounts, with a <c>review.digest.ready</c> event. Chasers are on
/// once <c>Review:Policy:Chasers</c> is set, or an org or team layer sets <c>chasers</c> (that team's digest only).
/// </summary>
public sealed class ReviewChaserService(
    IServiceScopeFactory scopes,
    IOptions<ReviewPolicySettings> policy,
    IOptions<ReviewSettings> settings,
    IReviewChaserStore store,
    ITeamHomeStore teamHome,
    IAskStore asks,
    IAskChatStore chat,
    IAntiphonMessagingProducer producer,
    TimeProvider time,
    ILogger<ReviewChaserService> logger,
    IReviewPolicyStore? layers = null,
    IChatChannelStore? channels = null,
    Layers.IReviewBundlePolicies? bundles = null)
{
    public const string Actor = "system:chasers";
    private const int MaxChatText = 3800;

    /// <summary>GitHub #288: a nudge is kept as chaser state under this kind, the gate id as its target.</summary>
    public const string NudgeKind = "nudge";
    public const string NudgeEvent = "review.nudge.sent";

    /// <summary>GitHub #288: one nudge per gate in this long.</summary>
    public static readonly TimeSpan NudgeCooldown = TimeSpan.FromMinutes(30);

    private sealed record Context(IReadOnlyList<ReviewRunSummaryDto> Runs, IReadOnlyList<ReviewPolicyLayer> Layers, DateTime Now)
    {
        /// <summary>GitHub #302: the org bundle's <c>chasers</c>, read after the stored org layer.</summary>
        public JsonNode? OrgBundle { get; init; }

        /// <summary>GitHub #302: each team's bundle <c>chasers</c> (null when its bundle sets none), read after its stored layer.</summary>
        public IReadOnlyDictionary<string, JsonNode?> TeamBundles { get; init; } = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
    }

    /// <summary>One scheduled pass at <paramref name="nowUtc"/>: every due digest, sent and recorded.</summary>
    public async Task<IReadOnlyList<ReviewChaserTickResult>> TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var probe = await ContextAsync([], stored, nowUtc, bundles?.NamedTeams() ?? [], ct);
        if (policy.Value.Chasers is null && !stored.Any(HasChasers) && probe.OrgBundle is null && probe.TeamBundles.Values.All(c => c is null))
            return [];
        var context = probe with { Runs = await ActiveRunsAsync(ct) };
        context = await WithTeamBundlesAsync(context, Teams(context), ct);
        var results = new List<ReviewChaserTickResult>();
        foreach (var team in Teams(context))
        {
            if (TeamConfig(team, context) is { } config && config.Enabled)
                results.AddRange(await DueAsync(ReviewChasers.TeamKind, team, config, config.TimeZone, context, ct));
        }

        var personal = ReviewChasers.ForPersonal(policy.Value.Chasers);
        if (context.Runs.Count > 0 && (policy.Value.Chasers is not null || SetsPersonal(context)))
        {
            var teamsOf = await TeamsOfAsync(null, ct);
            var authors = context.Runs.Select(r => r.Subject.AuthorLogin).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            context = await WithTeamBundlesAsync(context, authors.SelectMany(a => (IEnumerable<string>?)teamsOf.GetValueOrDefault(a) ?? []), ct);
            foreach (var login in authors)
            {
                if (!PersonalVerdict(login, teamsOf.GetValueOrDefault(login), context).On || Excluded(personal, login) is not null)
                    continue;
                var preference = await asks.FindPreferenceAsync(login, ct);
                if (preference is { Chasers: false })
                    continue;
                results.AddRange(await DueAsync(ReviewChasers.PersonalKind, login.ToLowerInvariant(), personal, preference?.TimeZone ?? personal.TimeZone, context, ct));
            }
        }

        return results;
    }

    /// <summary>The team's digest as it would go out now. <paramref name="team"/> is <c>org/team</c>.</summary>
    public async Task<ReviewChaserPreviewDto> PreviewTeamAsync(string team, CancellationToken ct)
    {
        var key = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new Exceptions.BadRequestException("A team is org/team.");
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var context = await ContextAsync(await ActiveRunsAsync(ct), stored, time.GetUtcNow().UtcDateTime, [key], ct);
        var config = TeamConfig(key, context);
        var by = ReviewChasers.TeamSwitchedBy(policy.Value.Chasers, TeamSources(key, context));
        var off = config is null ? "Chasers are off: Review:Policy:Chasers is not set, and no org or team layer sets chasers."
            : !config.Enabled ? $"The team digest is off for this team: {by}." : null;
        config ??= ReviewChasers.ForTeam(null, key, null, null);
        return await PreviewAsync(ReviewChasers.TeamKind, key, config, off, config.TimeZone, context, ct, Sentence(by));
    }

    /// <summary>The author's digest as it would go out now.</summary>
    public async Task<ReviewChaserPreviewDto> PreviewPersonalAsync(string login, CancellationToken ct)
    {
        var stored = layers is null ? [] : await layers.ListAsync(ct);
        var teamsOf = await TeamsOfAsync(login, ct);
        var mine = teamsOf.GetValueOrDefault(login);
        var context = await ContextAsync(await ActiveRunsAsync(ct), stored, time.GetUtcNow().UtcDateTime, (IEnumerable<string>?)mine ?? [], ct);
        var config = ReviewChasers.ForPersonal(policy.Value.Chasers);
        var preference = await asks.FindPreferenceAsync(login, ct);
        var verdict = PersonalVerdict(login, mine, context);
        var off = !verdict.On ? Sentence(verdict.Because)
            : preference is { Chasers: false } ? "You opted out of the personal digest (Inbox preferences)."
            : Excluded(config, login);
        return await PreviewAsync(ReviewChasers.PersonalKind, login.ToLowerInvariant(), config, off, preference?.TimeZone ?? config.TimeZone, context, ct,
            Sentence(verdict.Because));
    }

    private static string Sentence(string text) => char.ToUpperInvariant(text[0]) + text[1..].TrimEnd('.') + ".";

    private static string? Excluded(ReviewChasers.Config config, string login) =>
        config.ExcludeAuthors.Any(glob => ReviewChasers.Matches(glob, login)) ? "Your PRs are excluded (ExcludeAuthors)." : null;

    /// <summary>
    /// GitHub #304: whether <paramref name="login"/> gets the personal digest: a layer of one of their teams that sets
    /// <c>chasers.personal</c>, else the instance (<c>Personal:Teams</c> limits it to the members of the teams it lists).
    /// </summary>
    private ReviewChasers.PersonalVerdict PersonalVerdict(string login, IReadOnlySet<string>? teamsOfLogin, Context context)
    {
        var mine = teamsOfLogin ?? new HashSet<string>();
        bool? selected = policy.Value.Chasers?.Personal?.Teams is { Count: > 0 } configured
            ? configured.Select(ReviewTriggerSnapshot.NormalizeTeam).OfType<string>().Any(mine.Contains)
            : null;
        var teams = mine.Where(t => t.Contains('/')).Select(t => (t, (IReadOnlyList<ReviewChasers.Source>)TeamSources(t, context))).ToList();
        return ReviewChasers.PersonalFor(policy.Value.Chasers, selected, teams);
    }

    /// <summary>Whether any stored layer or bundle sets <c>chasers.personal</c> (a layer can turn the personal digest on for its members).</summary>
    private bool SetsPersonal(Context context) =>
        context.Layers.Any(l => l.Scope is ReviewPolicyLayering.OrgLayer or ReviewPolicyLayering.TeamLayer && Chasers(l)?["personal"] is not null)
        || context.OrgBundle?["personal"] is not null
        || context.TeamBundles.Values.Any(b => b?["personal"] is not null);

    /// <summary>
    /// Each person's effective teams (or just the login's), read once per pass: <c>org/slug</c> where the team's organization is known, and
    /// the bare slug. Sync stores the slug on the membership and the organization on the team, so a slug alone cannot match another org.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> TeamsOfAsync(string? login, CancellationToken ct)
    {
        var teams = (await teamHome.ListTeamsAsync(ct)).ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var membership in await teamHome.ListMembershipsAsync(null, login, ct))
        {
            var team = teams.GetValueOrDefault(membership.TeamKey);
            if (!membership.IsEffective || (team is { Active: false } && membership.Override is null))
                continue;
            if (!result.TryGetValue(membership.Login, out var keys))
                result[membership.Login] = keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            keys.Add(membership.TeamKey.ToLowerInvariant());
            if (team?.Organization is { } org && ReviewTriggerSnapshot.NormalizeTeam($"{org}/{membership.TeamKey}") is { } key)
                keys.Add(key);
        }

        return result.ToDictionary(p => p.Key, p => (IReadOnlySet<string>)p.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// GitHub #288: the PR's author pings whoever its open gate waits on: the assignee in their linked chat accounts, or else the gate
    /// team's chaser channel. Only the author may, once per gate per <see cref="NudgeCooldown"/>. A <c>review.nudge.sent</c> event records
    /// it (and is all there is when the person has no linked chat account or the team no channel).
    /// </summary>
    public async Task<ReviewNudgeResultDto> NudgeAsync(QueueItemDto item, string viewerLogin, CancellationToken ct)
    {
        var (gate, run) = (item.Gate, item.Run);
        if (!string.Equals(run.Subject.AuthorLogin.TrimStart('@'), viewerLogin.TrimStart('@'), StringComparison.OrdinalIgnoreCase))
            throw new Exceptions.ConflictException("Only the PR's author nudges its reviewers.", "review_nudge_not_author");
        var now = time.GetUtcNow().UtcDateTime;
        var target = gate.Id.ToString("D");
        if ((await store.FindAsync(NudgeKind, target, ct))?.LastSentAt is { } last && now - last < NudgeCooldown)
            throw new Exceptions.ConflictException(
                $"The reviewers were nudged {Math.Max(1, (int)(now - last).TotalMinutes)} min ago; the next nudge can go at {last + NudgeCooldown:HH:mm} UTC.",
                "review_nudge_too_soon");

        string to;
        string text;
        IReadOnlyList<string> sentTo;
        if (gate.AssigneeLogin is { Length: > 0 } assignee)
        {
            to = "@" + assignee.TrimStart('@');
            text = NudgeText(item, ReviewChasers.Person(assignee, gate.AssigneeDisplayName), now);
            sentTo = await DeliverAsync(ReviewChasers.PersonalKind, assignee.TrimStart('@').ToLowerInvariant(), ReviewChasers.ForPersonal(policy.Value.Chasers), text, ct);
        }
        else if (gate.TeamKey is { Length: > 0 } teamKey)
        {
            // A team key without an org (no org/team) has no chaser layer, so no channel: the event carries the nudge.
            var team = ReviewTriggerSnapshot.NormalizeTeam(teamKey);
            to = "@" + (team ?? teamKey.TrimStart('@'));
            text = NudgeText(item, to, now);
            if (team is null)
            {
                sentTo = [];
            }
            else
            {
                var stored = layers is null ? [] : await layers.ListAsync(ct);
                var config = TeamConfig(team, await ContextAsync([], stored, now, [team], ct)) ?? ReviewChasers.ForTeam(null, team, null, null);
                sentTo = await DeliverAsync(ReviewChasers.TeamKind, team, config, text, ct);
            }
        }
        else
        {
            throw new Exceptions.ConflictException("Nobody to nudge: the gate has no assignee and no owner team.", "review_nudge_no_one");
        }

        var evt = new { gateId = gate.Id, runId = run.Id, repo = run.Subject.Repo, prNumber = run.Subject.PrNumber, by = viewerLogin, to, at = now, sentTo, text };
        await store.SaveAsync(new ReviewChaserState { Kind = NudgeKind, Target = target, LastSentAt = now, UpdatedAt = now }, evt, ct, NudgeEvent);
        logger.LogInformation("Review nudge on gate {Gate} by {Author} to {To}: sent to {SentTo}", gate.Id, viewerLogin, to,
            sentTo.Count == 0 ? "no chat (event only)" : string.Join(", ", sentTo));
        return new ReviewNudgeResultDto(gate.Id, to, sentTo, now, now + NudgeCooldown, text);
    }

    private string NudgeText(QueueItemDto item, string who, DateTime now)
    {
        var run = item.Run;
        var reference = run.Subject.PrNumber is { } number ? $"{run.Subject.Repo}#{number}" : run.Subject.Repo;
        var pr = run.Subject.Url is { Length: > 0 } url ? $"[{reference}]({url})" : reference;
        var baseUrl = settings.Value.PublicBaseUrl?.TrimEnd('/') ?? "";
        var waited = item.SlaWorkingMinutes > 0
            ? $"waiting {Hours(item.AgeWorkingMinutes)} of a {Hours(item.SlaWorkingMinutes)} SLA (working time)"
            : $"waiting {Hours(item.AgeWorkingMinutes)} (working time)";
        return $"{ReviewChasers.Person(run.Subject.AuthorLogin, run.Subject.AuthorDisplayName)} asks {who} to look at {pr} \"{run.Subject.Title}\": " +
               $"{ReviewOpenGateDto.TitleFor(item.Gate.Kind, null)}, {waited}. [Open in Antiphon]({baseUrl}/reviews/{run.Id})";
    }

    private static string Hours(int minutes) => minutes < 60 ? $"{minutes}m" : $"{Math.Round(minutes / 60.0, minutes < 600 ? 1 : 0)}h";

    // ---- the pass ----

    private async Task<IReadOnlyList<ReviewChaserTickResult>> DueAsync(string kind, string target, ReviewChasers.Config config, string zoneId,
        Context context, CancellationToken ct)
    {
        var zone = ScheduleRecurrence.TryGetTimeZone(zoneId, out var found) ? found : TimeZoneInfo.Utc;
        if (ReviewChasers.LatestSlot(config, zone, context.Now) is not { } slot)
            return [];
        var state = await store.FindAsync(kind, target, ct);
        if (state?.LastSlotAt is { } last && last >= slot)
            return [];
        var next = new ReviewChaserState
        {
            Kind = kind, Target = target, LastSlotAt = slot, LastSentAt = state?.LastSentAt, LastHash = state?.LastHash, LastCount = state?.LastCount ?? 0,
            UpdatedAt = context.Now,
        };
        if (context.Now - slot > ReviewChasers.Grace)
        {
            await store.SaveAsync(next, null, ct);
            return [new(kind, target, "missed", slot, [])];
        }

        var digest = Build(kind, target, config, context);
        if (digest.Total == 0 && config.QuietWhenEmpty)
        {
            next.LastHash = digest.Hash;
            next.LastCount = 0;
            await store.SaveAsync(next, null, ct);
            return [new(kind, target, "empty", slot, [])];
        }

        if (Unchanged(state, digest, config, context.Now))
        {
            await store.SaveAsync(next, null, ct);
            return [new(kind, target, "unchanged", slot, [])];
        }

        var sentTo = await DeliverAsync(kind, target, config, digest.Text, ct);
        next.LastSentAt = context.Now;
        next.LastHash = digest.Hash;
        next.LastCount = digest.Total;
        await store.SaveAsync(next, Event(digest, config, sentTo, context.Now), ct);
        logger.LogInformation("Review chaser {Kind} {Target}: {Count} PRs, sent to {SentTo}", kind, target, digest.Total,
            sentTo.Count == 0 ? "no chat (event only)" : string.Join(", ", sentTo));
        return [new(kind, target, "sent", slot, sentTo)];
    }

    private static bool Unchanged(ReviewChaserState? state, ReviewChasers.Digest digest, ReviewChasers.Config config, DateTime now) =>
        state is { LastSentAt: { } sent } && state.LastHash == digest.Hash && now - sent < TimeSpan.FromHours(config.RepeatAfterHours);

    private async Task<ReviewChaserPreviewDto> PreviewAsync(string kind, string target, ReviewChasers.Config config, string? off, string zoneId,
        Context context, CancellationToken ct, string? because = null)
    {
        var digest = Build(kind, target, config, context);
        var state = await store.FindAsync(kind, target, ct);
        var zone = ScheduleRecurrence.TryGetTimeZone(zoneId, out var found) ? found : TimeZoneInfo.Utc;
        var sendsTo = await DestinationsAsync(kind, target, config, ct);
        var reason = off
                     ?? (digest.Total == 0 && config.QuietWhenEmpty ? "Nothing to list, and QuietWhenEmpty is on." : null)
                     ?? (Unchanged(state, digest, config, context.Now) ? $"The same list was sent within {config.RepeatAfterHours} hours (RepeatAfterHours)." : null);
        var note = reason is null && sendsTo.Count == 0
            ? kind == ReviewChasers.TeamKind
                ? "No chat channel is set for this team (Channel or Channels); only the review.digest.ready event carries it."
                : "No linked chat account (Inbox > Chat accounts); only the review.digest.ready event carries it."
            : null;
        return new ReviewChaserPreviewDto(kind, target, off is null, digest.Text, Items(digest.Items, context.Now), digest.Total, digest.Query, digest.Link,
            sendsTo, off is null && reason is null, reason ?? note, off is null ? ReviewChasers.NextSlot(config, zone, context.Now) : null, state?.LastSentAt,
            zone.Id, because)
        {
            Sections = SectionDtos(digest, context.Now), MaxLines = config.MaxLines, QuietWhenEmpty = config.QuietWhenEmpty,
        };
    }

    private ReviewChasers.Digest Build(string kind, string target, ReviewChasers.Config config, Context context)
    {
        var baseUrl = settings.Value.PublicBaseUrl?.TrimEnd('/') ?? "";
        var queryContext = new ReviewQueryContext(kind == ReviewChasers.PersonalKind ? target : null, [],
            new Dictionary<string, IReadOnlySet<string>>(), settings.Value.RunsList.EffectiveServiceAccounts, context.Now);
        if (kind == ReviewChasers.TeamKind)
            return BuildTeam(target, config, context, queryContext, baseUrl);
        var query = ReviewChasers.PersonalQuery(config);
        var parsed = ReviewRunQuery.Parse(query);
        var matching = context.Runs.Where(run => parsed.Matches(run, queryContext)).ToList();
        return ReviewChasers.Render(kind, target, ReviewChasers.PersonalItems(matching, target, config, context.Now, baseUrl), config, query, context.Now, baseUrl);
    }

    private ReviewChasers.Digest BuildTeam(string team, ReviewChasers.Config config, Context context, ReviewQueryContext queryContext, string baseUrl)
    {
        var digest = ReviewChasers.BuildTeam(context.Runs, team, config, queryContext, context.Now, baseUrl);
        foreach (var broken in digest.Sections.Where(s => s.Problem is not null))
            logger.LogWarning("The {Team} team digest's section '{Title}' has a query that does not parse: {Problem}", team, broken.Title, broken.Problem);
        return digest;
    }

    private static List<ReviewChaserItemDto> Items(IEnumerable<ReviewChasers.Item> items, DateTime now) =>
        items.Select(i => new ReviewChaserItemDto(i.RunId, i.Repo, i.PrNumber, i.Title, i.Author, i.Since,
            Math.Round(Math.Max(0, (now - i.Since).TotalHours), 1), i.Action, i.Link)).ToList();

    private static List<ReviewChaserSectionDto> SectionDtos(ReviewChasers.Digest digest, DateTime now) =>
        digest.Sections.Select(s => new ReviewChaserSectionDto(s.Title, s.Query, s.Link, Items(s.Items, now), s.Items.Count, s.Problem,
            s.MaxLines)).ToList();

    /// <summary>
    /// The <c>review.digest.ready</c> payload. GitHub #345: it carries the resolved <c>maxLines</c> (the chaser's, and each section's) and
    /// <c>quietWhenEmpty</c>, so an external notifier rendering the event itself follows the team layer without parsing <c>text</c>.
    /// </summary>
    internal static object Event(ReviewChasers.Digest digest, ReviewChasers.Config config, IReadOnlyList<string> sentTo, DateTime now) => new
    {
        kind = digest.Kind, target = digest.Target, at = now, total = digest.Total, query = digest.Query, link = digest.Link,
        items = Items(digest.Items, now), sections = SectionDtos(digest, now), maxLines = config.MaxLines,
        quietWhenEmpty = config.QuietWhenEmpty, text = digest.Text, sentTo,
    };

    // ---- delivery ----

    /// <summary>
    /// GitHub #298: where a message to a team (its <paramref name="channel"/>, <c>provider:conversationId</c>) or a person (their linked chat
    /// accounts) would go; the review stats digests deliver as the chasers do.
    /// </summary>
    public Task<IReadOnlyList<string>> DestinationsForAsync(string kind, string target, string? channel, CancellationToken ct) =>
        DestinationsAsync(kind, target, ReviewChasers.ForTeam(null, target, null, null) with { Channel = channel }, ct);

    /// <summary>GitHub #298: sends <paramref name="text"/> to the team channel or the person's linked chat accounts; the destinations reached.</summary>
    public Task<IReadOnlyList<string>> DeliverToAsync(string kind, string target, string? channel, string text, CancellationToken ct) =>
        DeliverAsync(kind, target, ReviewChasers.ForTeam(null, target, null, null) with { Channel = channel }, text, ct);


    private async Task<IReadOnlyList<string>> DestinationsAsync(string kind, string target, ReviewChasers.Config config, CancellationToken ct)
    {
        if (kind == ReviewChasers.TeamKind)
            return config.Channel is { } channel && await TeamChannelAsync(channel, ct) is { } found ? [$"{found.Provider}:{found.Conversation}"] : [];
        return (await chat.ListActiveLinksAsync([target], ct)).Where(l => l.Enabled).Select(l => $"{l.Provider}:{l.ConversationId}").Distinct().ToList();
    }

    private async Task<IReadOnlyList<string>> DeliverAsync(string kind, string target, ReviewChasers.Config config, string text, CancellationToken ct)
    {
        var sent = new List<string>();
        if (kind == ReviewChasers.TeamKind)
        {
            if (config.Channel is { } channel && await TeamChannelAsync(channel, ct) is { } found
                && await SendAsync(new ChannelReply { Channel = found.Provider, ConversationId = found.Conversation, ReplyHandle = found.ReplyHandle, Text = Cap(text) }, ct))
                sent.Add($"{found.Provider}:{found.Conversation}");
            return sent;
        }

        foreach (var link in (await chat.ListActiveLinksAsync([target], ct)).Where(l => l.Enabled).GroupBy(l => (l.Provider, l.ConversationId)).Select(g => g.First()))
        {
            if (await SendAsync(new ChannelReply { Channel = link.Provider, ConversationId = link.ConversationId, ReplyHandle = link.ConversationId, Text = Cap(text) }, ct))
                sent.Add($"{link.Provider}:{link.ConversationId}");
        }

        return sent;
    }

    /// <summary><c>provider:conversationId</c>, unless it names a registered channel that is turned off.</summary>
    private async Task<(string Provider, string Conversation, string? ReplyHandle)?> TeamChannelAsync(string channel, CancellationToken ct)
    {
        var at = channel.IndexOf(':');
        if (at <= 0 || at == channel.Length - 1)
            return null;
        var provider = channel[..at].Trim().ToLowerInvariant();
        var conversation = channel[(at + 1)..].Trim();
        var registered = channels is null ? null : await channels.FindByConversationAsync(provider, conversation, ct);
        if (registered is { Enabled: false })
        {
            logger.LogWarning("The review chaser channel {Channel} is turned off; the team digest is not posted there", channel);
            return null;
        }

        return (provider, conversation, registered?.ReplyHandle);
    }

    private async Task<bool> SendAsync(ChannelReply reply, CancellationToken ct)
    {
        try
        {
            await producer.SendAsync(reply, ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "A review chaser message to {Provider} could not be sent", reply.Channel);
            return false;
        }
    }

    // ---- inputs ----

    private async Task<IReadOnlyList<ReviewRunSummaryDto>> ActiveRunsAsync(CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
        var service = scope.ServiceProvider.GetRequiredService<ReviewService>();
        return (await service.ListRunsAsync(null, null, null, null, null, activeOnly: true, ct)).Items;
    }

    /// <summary>The teams to consider: the owner teams of the active runs, the teams with a channel, and the teams whose layer sets chasers.</summary>
    private IEnumerable<string> Teams(Context context) =>
        context.Runs.SelectMany(r => r.Subject.Owners).Where(o => o.Kind == "Team").Select(o => ReviewTriggerSnapshot.NormalizeTeam(o.Name))
            .Concat(policy.Value.Chasers?.Team?.Channels?.Keys.Select(ReviewTriggerSnapshot.NormalizeTeam) ?? [])
            .Concat(context.Layers.Where(l => l.Scope == ReviewPolicyLayering.TeamLayer && HasChasers(l)).Select(l => ReviewTriggerSnapshot.NormalizeTeam(l.Key)))
            .Concat(context.TeamBundles.Where(b => b.Value is not null).Select(b => b.Key))
            .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>GitHub #302: a context with the org bundle's chasers and those of the bundles of <paramref name="teams"/>.</summary>
    private async Task<Context> ContextAsync(IReadOnlyList<ReviewRunSummaryDto> runs, IReadOnlyList<ReviewPolicyLayer> stored, DateTime now,
        IEnumerable<string> teams, CancellationToken ct) =>
        await WithTeamBundlesAsync(new Context(runs, stored, now) { OrgBundle = bundles is null ? null : ChasersOf(await bundles.OrgAsync(ct)) }, teams, ct);

    /// <summary>GitHub #302: adds the bundle chasers of the teams not read yet.</summary>
    private async Task<Context> WithTeamBundlesAsync(Context context, IEnumerable<string> teams, CancellationToken ct)
    {
        if (bundles is null)
            return context;
        var read = new Dictionary<string, JsonNode?>(context.TeamBundles, StringComparer.Ordinal);
        foreach (var team in teams.Select(t => ReviewTriggerSnapshot.NormalizeTeam(t)).OfType<string>().Distinct(StringComparer.Ordinal).ToList())
        {
            if (!read.ContainsKey(team))
                read[team] = ChasersOf(await bundles.TeamAsync(team, ct));
        }

        return context with { TeamBundles = read };
    }

    private static JsonNode? ChasersOf(JsonObject? policy) =>
        policy?.FirstOrDefault(p => string.Equals(p.Key, "chasers", StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The team's settings, or null when chasers are off for it (no instance setting and no layer of its org or team sets them).</summary>
    private ReviewChasers.Config? TeamConfig(string team, Context context)
    {
        var sources = TeamSources(team, context);
        if (policy.Value.Chasers is null && !sources.Any(s => ReviewChasers.SetsTeam(s.Chasers)))
            return null;
        return ReviewChasers.ForTeamLayers(policy.Value.Chasers, team, [sources[0].Chasers, sources[1].Chasers], [sources[2].Chasers, sources[3].Chasers]);
    }

    /// <summary>A team's chasers layers, widest first: its org's stored layer and bundle, then its own stored layer and bundle.</summary>
    private List<ReviewChasers.Source> TeamSources(string team, Context context)
    {
        var org = team.Split('/')[0];
        var orgLayer = Chasers(context.Layers.FirstOrDefault(l => l.Scope == ReviewPolicyLayering.OrgLayer && string.Equals(l.Key, org, StringComparison.OrdinalIgnoreCase)));
        var teamLayer = Chasers(context.Layers.FirstOrDefault(l => l.Scope == ReviewPolicyLayering.TeamLayer
                                                                    && string.Equals(ReviewTriggerSnapshot.NormalizeTeam(l.Key), team, StringComparison.Ordinal)));
        return
        [
            new($"the org layer {org}", orgLayer),
            new("the org bundle's policy.yaml", context.OrgBundle),
            new($"the team layer {team}", teamLayer),
            new($"the {team} team bundle's policy.yaml", context.TeamBundles.GetValueOrDefault(team)),
        ];
    }

    private JsonNode? Chasers(ReviewPolicyLayer? layer)
    {
        if (layer is null)
            return null;
        try
        {
            return JsonNode.Parse(layer.PolicyJson) is JsonObject root
                ? root.FirstOrDefault(p => string.Equals(p.Key, "chasers", StringComparison.OrdinalIgnoreCase)).Value
                : null;
        }
        catch (System.Text.Json.JsonException ex)
        {
            logger.LogWarning(ex, "The {Scope} layer {Key} does not hold readable JSON; its chasers are skipped", layer.Scope, layer.Key);
            return null;
        }
    }

    private bool HasChasers(ReviewPolicyLayer layer) => Chasers(layer) is not null;

    private static string Cap(string text) => text.Length <= MaxChatText ? text : text[..MaxChatText];
}

/// <summary>GitHub #284: runs the review chasers once a minute.</summary>
public sealed class ReviewChaserScheduler(IServiceScopeFactory scopes, TimeProvider time, ILogger<ReviewChaserScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ReviewChaserService>().TickAsync(time.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A review chaser pass failed; the next pass tries again");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Stopped on its own (not by the host's shutdown): end cleanly, or the host reads it as a fault and stops the application.
                return;
            }
        }
    }
}
