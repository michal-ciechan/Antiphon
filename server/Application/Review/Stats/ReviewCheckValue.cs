using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Stats;

/// <summary>GitHub #358: <c>GET /api/review-stats/checks</c>: each check's selection, spend, findings, outcomes and value over a period.</summary>
public sealed record ReviewCheckValueDto(
    DateTime Since,
    DateTime Until,
    string? Team,
    string? Repo,
    int Runs,
    decimal ReviewerCostUsd,
    decimal UnattributedCostUsd,
    IReadOnlyList<ReviewCheckValueRowDto> Checks,
    IReadOnlyList<ReviewCheckGroupValueDto> Groups,
    bool Truncated);

/// <summary>
/// One check. Spend: an own group's calls are wholly the check's, a shared (or bypass) group's are split equally between its checks, so
/// <see cref="ReviewerCalls"/> may be fractional and the checks' costs add up to the groups'. Outcomes: useful is fixed, will fix or
/// agreed (accepted); pushback is dismissed or disputed; settled is useful, pushback or deferred. Open at close is a posted finding
/// still open on a merged or closed run.
/// </summary>
public sealed record ReviewCheckValueRowDto(
    string CheckId,
    string? Title,
    bool Shadow,
    int RoundsConsidered,
    int RoundsSelected,
    int PrsConsidered,
    int PrsSelected,
    double ReviewerCalls,
    decimal CostUsd,
    int Raised,
    int Inline,
    int Summary,
    int BelowBar,
    int VerifierDropped,
    int Fixed,
    int WillFix,
    int Agreed,
    int Deferred,
    int Dismissed,
    int Disputed,
    int Outdated,
    int Open,
    int OpenAtClose,
    double? StrictPrecision,
    double? PushbackRate,
    double? IgnoredRate,
    decimal? CostPerUsefulFinding,
    IReadOnlyList<string> Flags)
{
    /// <summary>The same check in the period before, or null when it was not considered, called or raised anything then.</summary>
    public ReviewCheckValueTrendDto? Previous { get; init; }
}

public sealed record ReviewCheckValueTrendDto(int RoundsSelected, decimal CostUsd, int Useful, double? StrictPrecision, decimal? CostPerUsefulFinding);

/// <summary>A reviewer group (replicas folded into their original group): own, bypass, shadow or shared.</summary>
public sealed record ReviewCheckGroupValueDto(string Key, string Kind, IReadOnlyList<string> CheckIds, int Calls, decimal CostUsd);

/// <summary>GitHub #358: builds the per-check report from the store's rows; no reads.</summary>
public static class ReviewCheckValue
{
    public const string OwnKind = "own";
    public const string BypassKind = "bypass";
    public const string ShadowKind = "shadow";
    public const string SharedKind = "shared";

    private const string BelowBar = "below-bar";

    public static ReviewCheckValueDto Build(ReviewCheckValueData data, IReadOnlySet<Guid> runs, IReadOnlySet<Guid>? previousRuns,
        ReviewStatsCheckSettings flags, DateTime since, DateTime until, string? team, string? repo, bool truncated)
    {
        var current = Tally(data, runs);
        var previous = previousRuns is null ? null : Tally(data, previousRuns);
        var rows = current.Checks.Values
            .Select(c => Row(c, flags) with
            {
                Previous = previous?.Checks.GetValueOrDefault(c.Id) is { } p && (p.Rounds.Count > 0 || p.Cost > 0 || p.Raised > 0)
                    ? new ReviewCheckValueTrendDto(p.Selected.Count, Round(p.Cost), p.Useful, Ratio(p.Useful, p.Settled), PerUseful(p))
                    : null,
            })
            .OrderByDescending(r => r.CostUsd).ThenBy(r => r.CheckId, StringComparer.Ordinal)
            .ToList();
        var groups = current.Groups.Values
            .Select(g => new ReviewCheckGroupValueDto(g.Key, g.Kind, g.Checks.Order(StringComparer.Ordinal).ToList(), g.Calls, Round(g.Cost)))
            .OrderByDescending(g => g.CostUsd).ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        return new ReviewCheckValueDto(since, until, team, repo, runs.Count, Round(current.Groups.Values.Sum(g => g.Cost)),
            Round(current.Unattributed), rows, groups, truncated);
    }

    private sealed class Check(string id)
    {
        public string Id { get; } = id;
        public string? Title;
        public bool Shadow;
        public readonly HashSet<(Guid, int)> Rounds = [];
        public readonly HashSet<(Guid, int)> Selected = [];
        public readonly HashSet<Guid> Prs = [];
        public readonly HashSet<Guid> PrsSelected = [];
        public double Calls;
        public decimal Cost;
        public int Raised, Inline, Summary, BelowBar, Dropped, Fixed, WillFix, Agreed, Deferred, Dismissed, Disputed, Outdated, Open, OpenAtClose;
        public int Useful => Fixed + WillFix + Agreed;
        public int Pushback => Dismissed + Disputed;
        public int Settled => Useful + Pushback + Deferred;
        public int Posted => Inline + Summary;
    }

    private sealed class Group(string key, string kind)
    {
        public string Key { get; } = key;
        public string Kind { get; } = kind;
        public readonly HashSet<string> Checks = new(StringComparer.Ordinal);
        public int Calls;
        public decimal Cost;
    }

    private sealed record Totals(Dictionary<string, Check> Checks, Dictionary<string, Group> Groups, decimal Unattributed);

    private static Totals Tally(ReviewCheckValueData data, IReadOnlySet<Guid> runs)
    {
        var checks = new Dictionary<string, Check>(StringComparer.OrdinalIgnoreCase);
        Check Of(string id) => checks.TryGetValue(id, out var c) ? c : checks[id] = new Check(id);

        foreach (var s in data.Selections.Where(s => runs.Contains(s.RunId)))
        {
            var c = Of(s.CheckId);
            c.Title = s.Title ?? c.Title;
            c.Shadow |= s.Shadow;
            c.Rounds.Add((s.RunId, s.Iteration));
            c.Prs.Add(s.RunId);
            if (s.Selected || s.ShadowSelected)
            {
                c.Selected.Add((s.RunId, s.Iteration));
                c.PrsSelected.Add(s.RunId);
            }
        }

        var groups = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byRound = data.Groups.Where(g => runs.Contains(g.RunId))
            .GroupBy(g => (g.RunId, g.Iteration, g.Key))
            .ToDictionary(g => g.Key, g => g.Last());
        foreach (var g in byRound.Values)
        {
            if (!groups.TryGetValue(g.SettingsKey, out var group))
                groups[g.SettingsKey] = group = new Group(g.SettingsKey, KindOf(g));
            group.Checks.UnionWith(g.CheckIds);
            if (g.Shadow)
                foreach (var id in g.CheckIds)
                    Of(id).Shadow = true;
        }

        var unattributed = 0m;
        foreach (var call in data.Calls.Where(c => runs.Contains(c.RunId)))
        {
            if (!byRound.TryGetValue((call.RunId, call.Iteration, call.GroupKey), out var g) || g.CheckIds.Count == 0)
            {
                unattributed += call.CostUsd;
                continue;
            }

            var group = groups[g.SettingsKey];
            group.Calls++;
            group.Cost += call.CostUsd;
            var share = call.CostUsd / g.CheckIds.Count;
            foreach (var id in g.CheckIds)
            {
                var c = Of(id);
                c.Calls += 1.0 / g.CheckIds.Count;
                c.Cost += share;
            }
        }

        foreach (var f in data.Findings.Where(f => runs.Contains(f.RunId)))
        {
            var c = Of(f.CheckId);
            c.Raised++;
            var belowBar = string.Equals(f.Placement, BelowBar, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(f.Placement, ReviewPlacementNames.BelowBar, StringComparison.OrdinalIgnoreCase);
            if (belowBar)
                c.BelowBar++;
            else if (string.Equals(f.Placement, "inline", StringComparison.OrdinalIgnoreCase))
                c.Inline++;
            else if (string.Equals(f.Placement, "summary", StringComparison.OrdinalIgnoreCase))
                c.Summary++;
            switch (f.Status)
            {
                case ReviewFindingStatus.Fixed: c.Fixed++; break;
                case ReviewFindingStatus.WillFix: c.WillFix++; break;
                case ReviewFindingStatus.Accepted: c.Agreed++; break;
                case ReviewFindingStatus.Deferred: c.Deferred++; break;
                case ReviewFindingStatus.Dismissed: c.Dismissed++; break;
                case ReviewFindingStatus.Disputed: c.Disputed++; break;
                case ReviewFindingStatus.Outdated: c.Outdated++; break;
                case ReviewFindingStatus.Open:
                    c.Open++;
                    if (f.RunEnded && !belowBar)
                        c.OpenAtClose++;
                    break;
            }
        }

        foreach (var d in data.Drops.Where(d => runs.Contains(d.RunId)))
            Of(d.CheckId).Dropped++;

        return new Totals(checks, groups, unattributed);
    }

    private static string KindOf(ReviewCheckValueGroupRow g) =>
        g.Shadow ? ShadowKind : g.Own ? OwnKind : g.Bypass ? BypassKind : SharedKind;

    private static ReviewCheckValueRowDto Row(Check c, ReviewStatsCheckSettings flags) =>
        new(c.Id, c.Title, c.Shadow, c.Rounds.Count, c.Selected.Count, c.Prs.Count, c.PrsSelected.Count, Math.Round(c.Calls, 2), Round(c.Cost),
            c.Raised, c.Inline, c.Summary, c.BelowBar, c.Dropped, c.Fixed, c.WillFix, c.Agreed, c.Deferred, c.Dismissed, c.Disputed, c.Outdated,
            c.Open, c.OpenAtClose, Ratio(c.Useful, c.Settled), Ratio(c.Pushback, c.Settled), Ratio(c.OpenAtClose, c.Posted), PerUseful(c),
            Flags(c, flags));

    /// <summary>
    /// The flags (Review:Stats:Checks): cost per useful finding over the threshold (or that much spent with none), selected on more than
    /// the share of the PRs that considered it (with enough PRs), strict precision under the threshold (with enough settled findings),
    /// and a shadow check that spent more than its threshold.
    /// </summary>
    private static List<string> Flags(Check c, ReviewStatsCheckSettings t)
    {
        var flags = new List<string>();
        if (t.CostPerUsefulFindingAbove > 0)
        {
            if (PerUseful(c) is { } per && per > t.CostPerUsefulFindingAbove)
                flags.Add($"costs {Money(per)} per useful finding (over {Money(t.CostPerUsefulFindingAbove)})");
            else if (!c.Shadow && c.Useful == 0 && c.Cost > t.CostPerUsefulFindingAbove)
                flags.Add($"spent {Money(c.Cost)} with no useful finding (over {Money(t.CostPerUsefulFindingAbove)})");
        }

        if (t.SelectedShareAbove is > 0 and < 1 && c.Prs.Count >= Math.Max(1, t.SelectedShareMinPrs)
            && (double)c.PrsSelected.Count / c.Prs.Count > t.SelectedShareAbove)
            flags.Add(string.Create(CultureInfo.InvariantCulture,
                $"selected on {c.PrsSelected.Count} of {c.Prs.Count} PRs (over {t.SelectedShareAbove:0.##})"));
        if (t.PrecisionBelow > 0 && c.Settled >= Math.Max(1, t.PrecisionMinSettled) && Ratio(c.Useful, c.Settled) is { } precision
            && precision < t.PrecisionBelow)
            flags.Add(string.Create(CultureInfo.InvariantCulture,
                $"strict precision {precision:0.00} over {c.Settled} settled findings (under {t.PrecisionBelow:0.##})"));
        if (c.Shadow && t.ShadowSpendAbove > 0 && c.Cost > t.ShadowSpendAbove)
            flags.Add($"shadow check spent {Money(c.Cost)}; it never posts (over {Money(t.ShadowSpendAbove)})");
        return flags;
    }

    private static decimal? PerUseful(Check c) => c.Useful > 0 ? Round(c.Cost / c.Useful) : null;

    private static double? Ratio(int part, int whole) => whole > 0 ? Math.Round((double)part / whole, 3) : null;

    private static decimal Round(decimal value) => Math.Round(value, 4);

    private static string Money(decimal value) => "$" + value.ToString("0.00", CultureInfo.InvariantCulture);
}
