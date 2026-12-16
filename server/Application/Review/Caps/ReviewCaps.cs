using System.Globalization;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Caps;

/// <summary>GitHub #303: the pure parts of the cap notices: which warnings are due, whether one still holds, and the chat text.</summary>
public static class ReviewCaps
{
    public const string Runs = "runs";
    public const string Rounds = "rounds";
    public const string Usd = "usd";
    public const string CredentialSpend = ReviewCredentialResolver.CapKind;
    public const string ProfileScope = "Profile";

    /// <summary>A trigger budget scope's limits (the strictest of its rules), thresholds and notify targets.</summary>
    public sealed record ScopeCaps(string Scope, string Key, int? MaxRuns, int? MaxRounds, decimal? MaxUsd, IReadOnlyList<int> Percents,
        decimal? NotifyAtUsd, ReviewCapNotifyTargets? Notify)
    {
        public bool Warns => Percents.Count > 0 || NotifyAtUsd is not null;
    }

    /// <summary>A warning that is due: its cap kind, threshold, the cap and the use.</summary>
    public sealed record Due(string CapKind, string Threshold, decimal? Limit, decimal Used);

    /// <summary>
    /// Each org, team and repo scope with a budget or a threshold: the strictest limit and threshold of its rules, every percentage.
    /// GitHub #303 follow-up: the instance rule's <c>notifyAtPercent</c>, <c>notifyAtUsd</c> and <c>notify</c> are the defaults of
    /// every such scope, field by field: a scope with a daily cap and no percentages (or no USD threshold) of its own takes the
    /// instance's, and a scope whose rules name no chat target takes the instance's target. <paramref name="configured"/> is the
    /// instance rule from configuration; a stored instance rule overrides it field by field.
    /// </summary>
    public static IReadOnlyList<ScopeCaps> Scopes(IEnumerable<ReviewTriggerRule> rules, ReviewTriggerRuleSettings? configured = null)
    {
        var live = rules.Where(r => !r.Deleted).ToList();
        var instance = live.Where(r => r.Origin.Scope == ReviewTriggerScope.Instance).Select(r => r.Settings)
            .Prepend(configured ?? new ReviewTriggerRuleSettings()).ToList();
        var percents = instance.LastOrDefault(s => s.NotifyAtPercent is { Count: > 0 })?.NotifyAtPercent?.Distinct().Order().ToList() ?? [];
        var usd = instance.LastOrDefault(s => s.NotifyAtUsd is not null)?.NotifyAtUsd;
        var notify = instance.LastOrDefault(s => Merge([s.Notify]) is not null)?.Notify;
        return live.Where(r => r.Origin.Scope is ReviewTriggerScope.Org or ReviewTriggerScope.Team or ReviewTriggerScope.Repo)
            .GroupBy(r => (Scope: r.Origin.Scope.ToString(), r.Origin.Key))
            .Select(g =>
            {
                var settings = g.Select(r => r.Settings).ToList();
                var own = settings.SelectMany(s => s.NotifyAtPercent ?? []).Distinct().Order().ToList();
                var capped = settings.Any(s => s.MaxRunsPerDay is not null || s.MaxRoundsPerDay is not null || s.MaxUsdPerDay is not null);
                return new ScopeCaps(g.Key.Scope, g.Key.Key, settings.Min(s => s.MaxRunsPerDay), settings.Min(s => s.MaxRoundsPerDay),
                    settings.Min(s => s.MaxUsdPerDay), own.Count > 0 || !capped ? own : percents,
                    settings.Min(s => s.NotifyAtUsd) ?? (capped ? usd : null), Merge(settings.Select(s => s.Notify)) ?? Merge([notify]));
            })
            .Where(s => s.MaxRuns is not null || s.MaxRounds is not null || s.MaxUsd is not null || s.Warns)
            .OrderBy(s => s.Scope, StringComparer.Ordinal).ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The first channel, and every person, of several rules' targets; null when none names any.</summary>
    public static ReviewCapNotifyTargets? Merge(IEnumerable<ReviewCapNotifyTargets?> targets)
    {
        var list = targets.OfType<ReviewCapNotifyTargets>().ToList();
        var channel = list.Select(t => t.Channel).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        var users = list.SelectMany(t => t.Users ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return channel is null && users.Count == 0 ? null : new ReviewCapNotifyTargets { Channel = channel, Users = users };
    }

    /// <summary>The warnings due for a scope's use today: each percentage of each limit reached, and the USD threshold reached.</summary>
    public static IReadOnlyList<Due> Warnings(ScopeCaps caps, int runs, int rounds, decimal spent)
    {
        var due = new List<Due>();
        foreach (var percent in caps.Percents)
        {
            if (caps.MaxRuns is { } maxRuns && maxRuns > 0 && runs >= maxRuns * percent / 100m)
                due.Add(new(Runs, PercentText(percent), maxRuns, runs));
            if (caps.MaxRounds is { } maxRounds && maxRounds > 0 && rounds >= maxRounds * percent / 100m)
                due.Add(new(Rounds, PercentText(percent), maxRounds, rounds));
            if (caps.MaxUsd is { } maxUsd && maxUsd > 0 && spent >= maxUsd * percent / 100m)
                due.Add(new(Usd, PercentText(percent), maxUsd, spent));
        }

        if (caps.NotifyAtUsd is { } at && spent >= at)
            due.Add(new(Usd, UsdText(at), caps.MaxUsd, spent));
        return due;
    }

    /// <summary>The warnings due for a credential profile's spend in its window.</summary>
    public static IReadOnlyList<Due> ProfileWarnings(decimal? cap, IReadOnlyList<int>? percents, decimal? notifyAtUsd, decimal spent)
    {
        var due = new List<Due>();
        foreach (var percent in (percents ?? []).Distinct().Order())
        {
            if (cap is { } limit && limit > 0 && spent >= limit * percent / 100m)
                due.Add(new(CredentialSpend, PercentText(percent), limit, spent));
        }

        if (notifyAtUsd is { } at && spent >= at)
            due.Add(new(CredentialSpend, UsdText(at), cap, spent));
        return due;
    }

    /// <summary>The use a warning's threshold stands for (<c>80%</c> of the cap, or <c>$150</c>); null when it cannot be read.</summary>
    public static decimal? ThresholdValue(string threshold, decimal? limit)
    {
        if (threshold.EndsWith('%') && int.TryParse(threshold[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var percent))
            return limit is { } cap ? cap * percent / 100m : null;
        return threshold.StartsWith('$') && decimal.TryParse(threshold[1..], NumberStyles.Number, CultureInfo.InvariantCulture, out var usd) ? usd : null;
    }

    public static string PercentText(int percent) => percent.ToString(CultureInfo.InvariantCulture) + "%";

    public static string UsdText(decimal usd) => "$" + usd.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>"team acme/platform", "repo acme/widgets", "credential profile 'automatic'".</summary>
    public static string Who(ReviewCapNotice notice) => notice.Scope switch
    {
        ProfileScope => $"credential profile '{notice.Label}'",
        _ => $"{notice.Scope.ToLowerInvariant()} {notice.Label}",
    };

    /// <summary>The chat message for an opened notice.</summary>
    public static string Text(ReviewCapNotice notice, string link)
    {
        var who = Who(notice);
        var used = Amount(notice.CapKind, notice.Used);
        var limit = notice.Limit is { } l ? Amount(notice.CapKind, l) : null;
        var what = What(notice.CapKind);
        if (notice.Event == ReviewCapNotice.Warning)
        {
            var reached = notice.Threshold.EndsWith('%')
                ? $"{who} reached {notice.Threshold} of its {limit} {what} ({used} used)"
                : $"{who} spent {used}, past the {notice.Threshold} warning{(limit is null ? "" : $" (cap {limit})")}";
            return $"Review cap warning: {reached}{Window(notice)}. {link}";
        }

        var first = notice.FirstRepo is null ? "" : $" First refused: {notice.FirstRepo}{(notice.FirstPr is { } pr ? $"#{pr}" : "")}.";
        if (notice.CapKind == CredentialSpend)
            return $"Review cap reached: {who} spent {used} of its {limit} cap; its model calls are refused (or run on Default) until the spend "
                + $"drops under the cap.{first} {link}";
        var resets = notice.WindowEnd is { } end ? $" Automatic reviews wait until {end:HH:mm} UTC;" : "";
        return $"Review cap reached: {who} used {used} of its {limit} {what} today (UTC).{resets} `/antiphon review` still starts a review.{first} {link}";
    }

    /// <summary>The chat message for a reached notice that closed.</summary>
    public static string ResetText(ReviewCapNotice notice, IReadOnlyList<ReviewCapSkippedPr> skipped, string link)
    {
        var who = Who(notice);
        var again = notice.CapKind == CredentialSpend ? $"{who} is under its cap again" : $"{who}'s daily {What(notice.CapKind)} budget starts again";
        if (skipped.Count == 0)
            return $"Review cap reset: {again}.";
        var listed = string.Join(", ", skipped.Take(10).Select(s => $"{s.Repo}#{s.Pr}")) + (skipped.Count > 10 ? $" and {skipped.Count - 10} more" : "");
        return $"Review cap reset: {again}; {skipped.Count} PR{(skipped.Count == 1 ? " was" : "s were")} skipped: {listed}. Run them from {link} "
            + "or with `/antiphon review`.";
    }

    private static string What(string capKind) => capKind switch
    {
        Runs => "automatic runs",
        Rounds => "automatic rounds",
        _ => "spend",
    };

    private static string Amount(string capKind, decimal value) => capKind is Usd or CredentialSpend
        ? "$" + value.ToString("0.00", CultureInfo.InvariantCulture)
        : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Window(ReviewCapNotice notice) => notice.Window == ReviewCapNotice.Rolling ? "" : " today (UTC)";
}
