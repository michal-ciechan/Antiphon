using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Chasers;

/// <summary>
/// GitHub #284: the review chasers' rules, without I/O. A team digest lists the team's clean PRs (no open finding above the bar, every
/// required check passed) waiting at an approval, a human review or a merge gate, or for the merge; a personal digest lists the PRs whose
/// next step is the author's. Each list is a review list query (GitHub #280), so the link in the message opens the same list.
/// </summary>
public static class ReviewChasers
{
    public const string TeamKind = "team";
    public const string PersonalKind = "personal";

    /// <summary>The event every digest emits, with its items, for external notifiers.</summary>
    public const string DigestEvent = "review.digest.ready";

    /// <summary>A slot is sent within this long of its time; a later tick (the server was down) records it as missed.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(90);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex ChannelShape = new(@"^[a-z][a-z0-9_-]{0,31}:\S{1,300}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];
    private const int AllDays = 0b111_1111;

    /// <summary>A chaser with its defaults applied.</summary>
    public sealed record Config(bool Enabled, IReadOnlyList<TimeOnly> Times, int Days, string TimeZone, string? Channel, double MinWaitHours,
        IReadOnlyList<string> ExcludeAuthors, IReadOnlyList<string> ExcludeRepos, bool QuietWhenEmpty, int MaxLines, bool MentionOwners,
        double RepeatAfterHours);

    /// <summary>One PR in a digest: since when it waits and what is asked.</summary>
    public sealed record Item(Guid RunId, string Repo, int? PrNumber, string Title, string Author, DateTime Since, string Action, string Link);

    /// <summary>A rendered digest: its items, the query and link that open the same list, the message and the hash of its list.</summary>
    public sealed record Digest(string Kind, string Target, IReadOnlyList<Item> Items, int Total, string Query, string Link, string Text, string Hash);

    // ---- configuration ----

    /// <summary>
    /// The team digest's settings for <paramref name="team"/>: the instance's, then the org layer's and the team layer's <c>chasers.team</c>
    /// key by key. A layer that sets <c>channel</c> wins over the instance's <c>Channels</c> entry for the team.
    /// </summary>
    public static Config ForTeam(ReviewChasersSettings? instance, string team, JsonNode? orgLayer, JsonNode? teamLayer) =>
        ForTeamLayers(instance, team, [orgLayer], [teamLayer]);

    /// <summary>
    /// GitHub #302: as <see cref="ForTeam"/> with several org and team layers, widest first (the stored org layer, then the org bundle; the
    /// stored team layer, then the team's bundle). A later layer's key replaces an earlier one's; a channel set by any team layer wins.
    /// </summary>
    public static Config ForTeamLayers(ReviewChasersSettings? instance, string team, IReadOnlyList<JsonNode?> orgLayers, IReadOnlyList<JsonNode?> teamLayers)
    {
        var merged = JsonSerializer.SerializeToNode(instance?.Team ?? new ReviewChaserSettings(), Json)!.AsObject();
        string? layerChannel = null;
        foreach (var (layer, isTeam) in orgLayers.Select(l => (l, false)).Concat(teamLayers.Select(l => (l, true))))
        {
            if (layer?["team"] is not JsonObject settings)
                continue;
            foreach (var (key, value) in settings)
            {
                var name = key.ToLowerInvariant() switch { "times" => "times", "days" => "days", "timezone" => "timeZone", "channel" => "channel",
                    "channels" => "channels", "minwaithours" => "minWaitHours", "excludeauthors" => "excludeAuthors", "excluderepos" => "excludeRepos",
                    "quietwhenempty" => "quietWhenEmpty", "maxlines" => "maxLines", "mentionowners" => "mentionOwners",
                    "repeatafterhours" => "repeatAfterHours", "enabled" => "enabled", "off" => "off", _ => null };
                if (name is null)
                    continue;
                if (name == "off")
                {
                    if (value?.GetValueKind() == JsonValueKind.True)
                        merged["enabled"] = false;
                    continue;
                }

                merged[name] = value?.DeepClone();
                if (name == "channel" && isTeam)
                    layerChannel = value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            }
        }

        var effective = merged.Deserialize<ReviewChaserSettings>(Json) ?? new ReviewChaserSettings();
        var channel = layerChannel
                      ?? effective.Channels?.FirstOrDefault(c => string.Equals(ReviewTriggerSnapshot.NormalizeTeam(c.Key), team, StringComparison.Ordinal)).Value
                      ?? effective.Channel;
        return Effective(effective, TeamKind) with { Channel = string.IsNullOrWhiteSpace(channel) ? null : channel.Trim() };
    }

    /// <summary>The personal digest's settings (the instance's only; a person's own time zone and opt-out are their preferences).</summary>
    public static Config ForPersonal(ReviewChasersSettings? instance) => Effective(instance?.Personal ?? new ReviewChaserSettings(), PersonalKind);

    /// <summary>One layer's chasers, named for a person to read: <c>the team layer acme/payments</c>.</summary>
    public sealed record Source(string Name, JsonNode? Chasers);

    /// <summary>
    /// GitHub #304 follow-up: the key that switched a team's digest on or off, in the order <see cref="ForTeamLayers"/> merges them (the
    /// last layer that sets <c>chasers.team.enabled</c> or <c>off</c>), else the instance's <c>Team:Enabled</c>, else the setting that
    /// turned chasers on at all.
    /// </summary>
    public static string TeamSwitchedBy(ReviewChasersSettings? instance, IReadOnlyList<Source> layers)
    {
        string? by = null;
        foreach (var layer in layers)
        {
            if (Switch(layer.Chasers?["team"]) is { } key)
                by = $"{layer.Name} sets chasers.team.{key}";
        }

        return by
               ?? (instance?.Team?.Enabled is { } enabled ? $"Review:Policy:Chasers:Team:Enabled is {(enabled ? "true" : "false")}"
                   : instance is not null ? "Review:Policy:Chasers is set, which turns the team digest on for every team (Team:Enabled is unset)"
                   : layers.FirstOrDefault(l => SetsTeam(l.Chasers)) is { } first ? $"{first.Name} sets chasers, which turns this team's digest on"
                   : "Review:Policy:Chasers is not set, and no org or team layer sets chasers");
    }

    /// <summary>
    /// Whether a layer's <c>chasers</c> turn its team's digest on: any <c>chasers</c> does, except one that only sets <c>personal</c> (GitHub
    /// #304 follow-up: switching the members' personal digest leaves the team digest alone).
    /// </summary>
    public static bool SetsTeam(JsonNode? chasers) =>
        chasers is not null && !(chasers is JsonObject keys && keys.Count > 0 && keys.All(k => k.Key.Equals("personal", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Whether a person gets the personal digest, and the key that decided it.</summary>
    public sealed record PersonalVerdict(bool On, string Because);

    /// <summary>
    /// GitHub #304 follow-up: an org or team layer turns the personal digest on (<c>chasers.personal.enabled: true</c>) or off
    /// (<c>enabled: false</c> or <c>off: true</c>) for its members. <paramref name="teams"/> are the person's effective teams, each with its
    /// layers widest first (the org's stored layer and bundle, then the team's); within a team the last that sets it wins, and across teams
    /// on wins. Without a layer that says, the instance decides: <c>Review:Policy:Chasers</c> set, <c>Personal:Enabled</c> not false, and a
    /// member of <c>Personal:Teams</c> when it lists any (<paramref name="inSelectedTeams"/>; null when it lists none).
    /// </summary>
    public static PersonalVerdict PersonalFor(ReviewChasersSettings? instance, bool? inSelectedTeams, IReadOnlyList<(string Team, IReadOnlyList<Source> Layers)> teams)
    {
        PersonalVerdict? off = null;
        foreach (var (team, layers) in teams.OrderBy(t => t.Team, StringComparer.Ordinal))
        {
            PersonalVerdict? verdict = null;
            foreach (var layer in layers)
            {
                if (Switch(layer.Chasers?["personal"]) is { } key)
                    verdict = new PersonalVerdict(key == "enabled: true", $"{layer.Name} sets chasers.personal.{key} for its members ({team})");
            }

            if (verdict is { On: true })
                return verdict;
            off ??= verdict;
        }

        if (off is not null)
            return off;
        if (instance is null)
            return new PersonalVerdict(false, "Chasers are off: Review:Policy:Chasers is not set, and no layer of your teams sets chasers.personal.");
        if (instance.Personal?.Enabled is false)
            return new PersonalVerdict(false, "The personal digest is off (Review:Policy:Chasers:Personal:Enabled).");
        if (inSelectedTeams is false)
            return new PersonalVerdict(false, "You are outside the teams selected by Review:Policy:Chasers:Personal:Teams.");
        return new PersonalVerdict(true, inSelectedTeams is true ? "Review:Policy:Chasers:Personal:Teams lists one of your teams"
            : instance.Personal?.Enabled is true ? "Review:Policy:Chasers:Personal:Enabled is true"
            : "Review:Policy:Chasers is set, which turns the personal digest on for every author (Personal:Enabled is unset)");
    }

    // "enabled: true", "enabled: false" or "off: true" when the settings switch the digest; the last such key wins, as in the merge.
    private static string? Switch(JsonNode? settings)
    {
        if (settings is not JsonObject keys)
            return null;
        string? found = null;
        foreach (var (key, value) in keys)
        {
            var kind = value?.GetValueKind();
            if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase) && kind is JsonValueKind.True or JsonValueKind.False)
                found = kind == JsonValueKind.True ? "enabled: true" : "enabled: false";
            else if (key.Equals("off", StringComparison.OrdinalIgnoreCase) && kind == JsonValueKind.True)
                found = "off: true";
        }

        return found;
    }

    private static Config Effective(ReviewChaserSettings s, string kind) => new(
        s.Enabled ?? true,
        (s.Times is { Count: > 0 } ? s.Times : ["09:30"]).Select(t => TryTime(t, out var time) ? time : (TimeOnly?)null).OfType<TimeOnly>().Distinct()
            .Order().ToList(),
        TryDays(s.Days, out var days) ? days : DaysOf("Mon-Fri"),
        string.IsNullOrWhiteSpace(s.TimeZone) ? "UTC" : s.TimeZone.Trim(),
        null,
        Math.Clamp(s.MinWaitHours ?? (kind == TeamKind ? 4 : 2), 0, 24 * 30),
        Clean(s.ExcludeAuthors),
        Clean(s.ExcludeRepos),
        s.QuietWhenEmpty ?? true,
        Math.Clamp(s.MaxLines ?? 10, 1, 50),
        s.MentionOwners ?? false,
        Math.Clamp(s.RepeatAfterHours ?? 20, 0, 24 * 30));

    private static List<string> Clean(List<string>? values) =>
        values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim().TrimStart('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

    /// <summary>The configuration problems of <c>Review:Policy:Chasers</c>, one line each, named by key.</summary>
    public static IEnumerable<string> Problems(string root, ReviewChasersSettings? chasers)
    {
        if (chasers is null)
            yield break;
        foreach (var team in chasers.Personal?.Teams ?? [])
        {
            if (string.IsNullOrWhiteSpace(team) || ReviewTriggerSnapshot.NormalizeTeam(team) is null)
                yield return $"{root}:Personal:Teams: '{team}' is not a team (org/team).";
        }

        foreach (var (name, chaser) in new[] { ("Team", chasers.Team), ("Personal", chasers.Personal) })
        {
            if (chaser is null)
                continue;
            var at = $"{root}:{name}";
            foreach (var time in chaser.Times ?? [])
            {
                if (!TryTime(time, out _))
                    yield return $"{at}:Times: '{time}' is not a time of day (HH:mm, for example 09:30).";
            }

            if (chaser.Days is { } daysText && !TryDays(daysText, out _))
                yield return $"{at}:Days: '{daysText}' is not a set of days (Mon-Fri, Daily, or names such as Mon,Wed,Fri).";
            if (!string.IsNullOrWhiteSpace(chaser.TimeZone) && !ScheduleRecurrence.TryGetTimeZone(chaser.TimeZone, out _))
                yield return $"{at}:TimeZone: '{chaser.TimeZone}' is not a known time zone (an IANA name such as Europe/London).";
            if (chaser.Channel is { } channel && !ChannelShape.IsMatch(channel.Trim()))
                yield return $"{at}:Channel: '{channel}' is not provider:conversationId (for example slack:C0123ABC).";
            foreach (var (team, value) in chaser.Channels ?? [])
            {
                if (ReviewTriggerSnapshot.NormalizeTeam(team) is null)
                    yield return $"{at}:Channels: '{team}' is not a team (org/team).";
                if (!ChannelShape.IsMatch(value?.Trim() ?? ""))
                    yield return $"{at}:Channels:{team}: '{value}' is not provider:conversationId.";
            }

            if (chaser.MinWaitHours is < 0 or > 720)
                yield return $"{at}:MinWaitHours: {chaser.MinWaitHours} is outside 0 to 720.";
            if (chaser.MaxLines is < 1 or > 50)
                yield return $"{at}:MaxLines: {chaser.MaxLines} is outside 1 to 50.";
            if (chaser.RepeatAfterHours is < 0 or > 720)
                yield return $"{at}:RepeatAfterHours: {chaser.RepeatAfterHours} is outside 0 to 720.";
        }
    }

    public static bool TryTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>Days as a mask (bit <c>1 &lt;&lt; (int)DayOfWeek</c>): <c>Daily</c>, <c>Weekdays</c>, <c>Weekends</c>, names and ranges.</summary>
    public static bool TryDays(string? text, out int mask)
    {
        mask = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var part in text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var word = part.ToLowerInvariant();
            if (word is "daily" or "everyday" or "all")
            {
                mask |= AllDays;
                continue;
            }

            if (word is "weekdays")
            {
                mask |= DaysOf("Mon-Fri");
                continue;
            }

            if (word is "weekends")
            {
                mask |= 1 << (int)DayOfWeek.Saturday | 1 << (int)DayOfWeek.Sunday;
                continue;
            }

            var range = word.Split('-');
            if (range.Length is < 1 or > 2 || range.Any(r => Day(r) < 0))
                return false;
            var from = Day(range[0]);
            var to = Day(range[^1]);
            for (var d = from; ; d = (d + 1) % 7)
            {
                mask |= 1 << d;
                if (d == to)
                    break;
            }
        }

        return mask != 0;
    }

    private static int DaysOf(string text) => TryDays(text, out var mask) ? mask : AllDays;

    private static int Day(string text) =>
        text.Length >= 3 ? Array.IndexOf(DayNames, text[..3]) : -1;

    // ---- schedule ----

    /// <summary>The latest scheduled time at or before <paramref name="nowUtc"/> (in the last eight days), in UTC; null when none.</summary>
    public static DateTime? LatestSlot(Config config, TimeZoneInfo zone, DateTime nowUtc)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone).Date;
        for (var back = 0; back <= 8; back++)
        {
            var day = today.AddDays(-back);
            if ((config.Days & 1 << (int)day.DayOfWeek) == 0)
                continue;
            foreach (var time in config.Times.OrderDescending())
            {
                var slot = ScheduleRecurrence.LocalWallToUtc(zone, day.Add(time.ToTimeSpan()));
                if (slot <= nowUtc)
                    return slot;
            }
        }

        return null;
    }

    /// <summary>The next scheduled time after <paramref name="nowUtc"/> (in the next eight days), in UTC; null when none.</summary>
    public static DateTime? NextSlot(Config config, TimeZoneInfo zone, DateTime nowUtc)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone).Date;
        for (var ahead = 0; ahead <= 8; ahead++)
        {
            var day = today.AddDays(ahead);
            if ((config.Days & 1 << (int)day.DayOfWeek) == 0)
                continue;
            foreach (var time in config.Times.Order())
            {
                var slot = ScheduleRecurrence.LocalWallToUtc(zone, day.Add(time.ToTimeSpan()));
                if (slot > nowUtc)
                    return slot;
            }
        }

        return null;
    }

    // ---- the lists ----

    /// <summary>
    /// The team digest's list: the team's clean PRs waiting at an approval, a human review or a merge gate, or for the merge, leaving out
    /// the excluded authors and repositories.
    /// </summary>
    public static string TeamQuery(string team, Config config) =>
        $"owner:@{team} clean:true (gate:approval,human-review,merge OR status:awaiting-merge){Exclusions(config)}";

    /// <summary>
    /// The personal digest's list, read as the author: their PRs waiting on them (fixes, a reply, a failed required check, a question
    /// addressed to them), at a merge gate, or behind their head.
    /// </summary>
    public static string PersonalQuery(Config config) =>
        $"author:@me (waiting:me OR checks:failed OR gate:merge OR behind:true){Exclusions(config)}";

    private static string Exclusions(Config config) =>
        string.Concat(config.ExcludeAuthors.Select(a => $" -author:{Quote(a)}").Concat(config.ExcludeRepos.Select(r => $" -repo:{Quote(r)}")));

    private static string Quote(string value) => value.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '"') ? $"\"{value.Replace("\"", "")}\"" : value;

    /// <summary>The team digest's lines for these (already matching) runs: oldest wait first, those waiting under the minimum left out.</summary>
    public static List<Item> TeamItems(IEnumerable<ReviewRunSummaryDto> runs, string team, Config config, DateTime nowUtc, string baseUrl) =>
        runs.Select(run =>
            {
                var gate = run.OpenGate;
                var since = gate?.OpenedAt ?? run.UpdatedAt;
                var action = gate?.Kind switch
                {
                    ReviewGateKind.ApprovalGate => $"needs {Who(gate, team)} approval",
                    ReviewGateKind.ReviewGate => $"needs a review by {Who(gate, team)}",
                    ReviewGateKind.MergeGate => "ready to merge",
                    _ => "approved, waiting for the merge",
                };
                if (gate?.ReasonDetails is { Count: > 0 } reasons)
                    action += $" ({Short(reasons[0].Text, 80)})";
                // GitHub #334: an approval on GitHub the gate only shows (AcceptHostApproval flag, or of an earlier head).
                if (gate?.HostApproval is { DismissedAt: null } seen)
                    action += $" · already approved on GitHub by @{seen.Login}";
                if (config.MentionOwners)
                {
                    var users = run.Subject.Owners.Where(o => o.Kind == "User").Select(o => "@" + o.Name.TrimStart('@')).Take(5).ToList();
                    if (users.Count > 0)
                        action += $" · cc {string.Join(' ', users)}";
                }

                return new Item(run.Id, run.Subject.Repo, run.Subject.PrNumber, run.Subject.Title, run.Subject.AuthorLogin, since, action, RunLink(baseUrl, run.Id));
            })
            .Where(item => nowUtc - item.Since >= TimeSpan.FromHours(config.MinWaitHours))
            .OrderBy(item => item.Since).ThenBy(item => item.RunId).ToList();

    /// <summary>The personal digest's lines for <paramref name="login"/>: what each PR needs from them, oldest first.</summary>
    public static List<Item> PersonalItems(IEnumerable<ReviewRunSummaryDto> runs, string login, Config config, DateTime nowUtc, string baseUrl) =>
        runs.Select(run =>
            {
                var parts = new List<string>();
                var aboveBar = run.OpenFindings - run.OpenBelowBar - run.OpenAdvice;
                if (aboveBar > 0)
                {
                    var counts = new[] { (run.OpenBlockers, "blocker"), (run.OpenMajors, "major"), (run.OpenMinors, "minor"), (run.OpenNits, "nit") }
                        .Where(c => c.Item1 > 0).Select(c => $"{c.Item1} {c.Item2}").ToList();
                    parts.Add($"{(counts.Count > 0 ? string.Join(", ", counts) : aboveBar.ToString(CultureInfo.InvariantCulture))} open");
                }

                var gate = run.OpenGate;
                if (gate?.Kind == ReviewGateKind.DisputedFindings)
                    parts.Add("a disputed finding to answer");
                if (gate is not null && gate.AddressedTo.Contains(login, StringComparer.OrdinalIgnoreCase))
                    parts.Add("a question for you");
                if (run.Checks is { State: "failed" } checks)
                    parts.Add($"CI failed: {string.Join(", ", checks.Checks.Where(c => c.State == "failed").Select(c => c.Name).Take(3))}");
                if (gate?.Kind == ReviewGateKind.MergeGate)
                    parts.Add("ready for you to merge");
                if (run.BehindHeadSha is not null)
                    parts.Add("behind the PR head: push or recheck");
                if (parts.Count == 0)
                    parts.Add("waiting for you");
                return new Item(run.Id, run.Subject.Repo, run.Subject.PrNumber, run.Subject.Title, run.Subject.AuthorLogin, run.UpdatedAt,
                    string.Join(" · ", parts), RunLink(baseUrl, run.Id));
            })
            .Where(item => nowUtc - item.Since >= TimeSpan.FromHours(config.MinWaitHours))
            .OrderBy(item => item.Since).ThenBy(item => item.RunId).ToList();

    private static string Who(ReviewOpenGateDto gate, string team) =>
        gate.AssigneeLogin is { Length: > 0 } assignee ? "@" + assignee : "@" + team;

    // ---- the message ----

    /// <summary>The digest as it is sent: a heading, up to <see cref="Config.MaxLines"/> lines and "+N more", and the link to the list.</summary>
    public static Digest Render(string kind, string target, IReadOnlyList<Item> items, Config config, string query, DateTime nowUtc, string baseUrl)
    {
        var link = $"{baseUrl}/reviews?q={Uri.EscapeDataString(query)}";
        var text = new StringBuilder();
        var count = items.Count == 1 ? "1 PR" : $"{items.Count} PRs";
        if (kind == TeamKind)
        {
            text.Append(items.Count == 0
                ? $"**Review chaser for {target}: no PR is waiting for an approval or a merge.**"
                : $"**Review chaser for {target}: {count} ready, waiting for an approval or a merge** (oldest first)");
        }
        else
        {
            text.Append(items.Count == 0 ? "**Your review actions: nothing to do.**" : $"**Your review actions: {count}**")
                .Append("\nMy actions: ").Append(link);
        }

        foreach (var item in items.Take(config.MaxLines))
        {
            text.Append("\n- ").Append(item.PrNumber is { } pr ? $"{item.Repo}#{pr}" : item.Repo).Append(" · ").Append(Short(item.Title, 80));
            if (kind == TeamKind)
                text.Append(" · waiting ").Append(Waited(nowUtc - item.Since));
            text.Append(" · ").Append(item.Action).Append(" · [").Append(kind == TeamKind ? "run" : "open").Append("](").Append(item.Link).Append(')');
        }

        if (items.Count > config.MaxLines)
            text.Append("\n+").Append(items.Count - config.MaxLines).Append(" more");
        if (kind == TeamKind && items.Count > 0)
            text.Append("\nAll of them: ").Append(link);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', items.Select(i => $"{i.RunId:N}|{i.Action}")))));
        return new Digest(kind, target, items, items.Count, query, link, text.ToString(), hash);
    }

    /// <summary>A wait as people say it: 40m, 5h, 2d.</summary>
    public static string Waited(TimeSpan wait) =>
        wait.TotalHours < 1 ? $"{Math.Max(0, (int)wait.TotalMinutes)}m" : wait.TotalDays < 1 ? $"{(int)wait.TotalHours}h" : $"{(int)wait.TotalDays}d";

    /// <summary>Whether <paramref name="glob"/> (<c>*</c> wildcards, case ignored) matches <paramref name="value"/>.</summary>
    public static bool Matches(string glob, string value) =>
        Regex.IsMatch(value, "^" + Regex.Escape(glob).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    private static string RunLink(string baseUrl, Guid runId) => $"{baseUrl}/reviews/{runId}";

    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
