using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One reviewer group: its checks, whether it is a bypass group, its tier and its suffix size.</summary>
public sealed record ReviewGroup(string Key, IReadOnlyList<string> CheckIds, bool Bypass, string Tier, int Tokens)
{
    /// <summary>The original group's settings key, stored on replicas only.</summary>
    public string? OriginalGroupKey { get; init; }

    /// <summary>
    /// GitHub #390: each of <see cref="CheckIds"/>'s prompt hash, which the model-call cache keys the group's reviewer on in place of the
    /// whole checks layer; null in outputs stored before it existed (the reviewer is then keyed on the check ids alone).
    /// </summary>
    public IReadOnlyDictionary<string, string>? CheckHashes { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string SettingsGroupKey => OriginalGroupKey ?? Key;

    /// <summary>
    /// GitHub #143: the model the group's checks resolved to and why (<c>tier cheap from check</c>), or the severity rule's
    /// tier with source <c>severity</c>. Null in outputs stored before it existed, which read as the severity rule.
    /// </summary>
    public ReviewModelRoute? Route { get; init; }

    /// <summary>The route, or the severity rule's route for <see cref="Tier"/> when none was stored.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewModelRoute EffectiveRoute => Route ?? ReviewModelRoute.Severity(Tier);

    /// <summary>The completion chain the group's checks chose, else null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Chain => Route is { Kind: ReviewModelChoice.ChainKind } route ? route.Name : null;

    /// <summary>The CLI profile the group's checks chose, else null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Profile => Route is { Kind: ReviewModelChoice.ProfileKind } route ? route.Name : null;

    /// <summary>GitHub #153: the tier whose reviewer agent answers when the group's completion chain gives no usable answer, else null.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ChainFallback => Route is { Kind: ReviewModelChoice.ChainKind } route ? route.Fallback : null;

    /// <summary>
    /// GitHub #153: the categories of the group's checks that a front matter, folder or category route moved to a chosen model,
    /// in order; null when none was (and in outputs stored before it existed).
    /// </summary>
    public IReadOnlyList<string>? RoutedFrom { get; init; }

    /// <summary>
    /// GitHub #210: a group of shadow checks only, keyed <c>shadow-&lt;key&gt;</c>. Its reviewer runs like any other, but collate keeps
    /// its findings apart: recorded on the run, never verified, stored, posted or counted toward approval, blocking or a gate.
    /// </summary>
    public bool Shadow { get; init; }

    /// <summary>
    /// GitHub #270: a group of one <c>own</c> check (<c>group: own</c> or <c>Review:Policy:OwnGroupChecks</c>). A shared reviewer session
    /// runs these after the bin-packed groups, or gives each a fresh context (<c>Review:Reviewers:FreshSessionForOwn</c>). False in outputs
    /// stored before it existed.
    /// </summary>
    public bool Own { get; init; }

    /// <summary>GitHub #210: the key prefix of a shadow group.</summary>
    public const string ShadowPrefix = "shadow-";
}

/// <summary>GitHub #153: the values of <c>Review:Policy:RoutedGrouping</c> (see <see cref="Settings.ReviewPolicySettings.RoutedGrouping"/>).</summary>
public static class ReviewRoutedGrouping
{
    public const string Split = "split";
    public const string Absorb = "absorb";
    public const string Merge = "merge";

    public static readonly IReadOnlyList<string> All = [Split, Absorb, Merge];

    /// <summary>The grouping named by <paramref name="value"/> (case-insensitive), or null for anything else.</summary>
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Split => Split,
        Absorb => Absorb,
        Merge => Merge,
        _ => null,
    };
}

/// <summary>
/// Grouping (design 4.5): selected checks are bin-packed into reviewer groups by category affinity
/// and the group-suffix token budget. A check in a bypass category always goes into that category's
/// own group. A group's tier comes from its most severe check (blast radius raises it later). Pure.
/// GitHub #143: checks whose model was chosen by front matter, folder or category (<see cref="ReviewModelRouting"/>) are
/// grouped apart, one partition per model, so checks with different resolved models never share a reviewer. Their group
/// keys carry the model after <c>@</c> (<c>style@cheap</c>, <c>naming@chain-completions-cheap</c>); groups on the severity
/// rule keep the keys they always had. GitHub #153: that split is the default; <c>Review:Policy:RoutedGrouping</c> can instead
/// absorb tier-routed checks into the groups they would join anyway, or merge each model's routed checks into one reviewer.
/// </summary>
public static class ReviewGrouping
{
    private const int MaxGroupKeyLength = 200;
    public const string DeepTier = "deep";
    public const string StandardTier = "standard";

    /// <param name="ownGroupChecks">
    /// GitHub #73: check ids that get a reviewer of their own (as does a check with <c>group: own</c>), without the
    /// posting and verification rules of a bypass category. A bypass check stays in its bypass group.
    /// </param>
    /// <param name="routes">GitHub #143: the chosen model per check id; a check with no row follows the severity rule.</param>
    /// <param name="routedGrouping">
    /// GitHub #153: <see cref="ReviewRoutedGrouping.Split"/> (null, the default: one partition per chosen model, as before),
    /// <see cref="ReviewRoutedGrouping.Absorb"/> (a tier-routed check stays in the group it would join without its route; the
    /// group runs on the most capable tier any member needs) or <see cref="ReviewRoutedGrouping.Merge"/> (one reviewer per chosen
    /// model, across categories, split only by the budget).
    /// </param>
    /// <param name="tiers">GitHub #153: the tiers least capable first (<c>Review:Agents:Tiers</c>), for absorb; default cheap, standard, deep.</param>
    public static IReadOnlyList<ReviewGroup> Group(IReadOnlyList<ReviewCheck> checks, IReadOnlyList<string> bypassCategories, int tokenBudget,
        IReadOnlyCollection<string>? ownGroupChecks = null, IReadOnlyDictionary<string, ReviewModelRoute>? routes = null,
        string? routedGrouping = null, IReadOnlyList<string>? tiers = null)
    {
        var budget = Math.Max(1, tokenBudget);
        var mode = ReviewRoutedGrouping.Parse(routedGrouping) ?? ReviewRoutedGrouping.Split;
        var tierOrder = tiers ?? Settings.ReviewAgentSettings.DefaultTiers;
        var groups = new List<ReviewGroup>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ReviewModelRoute? RouteOf(ReviewCheck check) => routes is not null && routes.TryGetValue(check.Id, out var route) ? route : null;
        // GitHub #153: under absorb a check routed to a tier stays in the severity partition, and its group's tier covers it.
        bool Absorbed(ReviewModelRoute route) => mode == ReviewRoutedGrouping.Absorb && route.Kind == ReviewModelChoice.TierKind;
        int Rank(string tier) => tierOrder.ToList().FindIndex(t => string.Equals(t, tier, StringComparison.OrdinalIgnoreCase));
        bool IsBypass(ReviewCheck check) => bypassCategories.Any(b => check.Flags.Contains(b, StringComparer.OrdinalIgnoreCase));

        // The severity partition first, with the keys and order it always had; then one partition per chosen model.
        var partitions = checks.GroupBy(c => RouteOf(c) is { } r && !Absorbed(r) ? r.ChoiceKey : "")
            .OrderBy(p => p.Key.Length == 0 ? 0 : 1).ThenBy(p => p.Key, StringComparer.Ordinal)
            .ToList();
        foreach (var partition in partitions)
        {
            var members = partition.ToList();
            ReviewModelRoute? route = null;
            if (partition.Key.Length > 0)
            {
                var first = RouteOf(members[0])!;
                var sources = members.Select(c => RouteOf(c)!.Source).Distinct(StringComparer.Ordinal)
                    .OrderBy(SourceRank).ToList();
                route = first with { Source = string.Join('+', sources) };
            }

            if (route is not null && mode == ReviewRoutedGrouping.Merge)
                MergePartition(members, route);
            else
                GroupPartition(members, route);
        }

        return groups;

        string Unique(string key, string suffix)
        {
            var candidate = key + suffix;
            for (var n = 2; !keys.Add(candidate); n++)
                candidate = $"{key}-{n}{suffix}";
            return candidate;
        }

        // GitHub #153: a severity-partition group's tier and route. With no absorbed member it is the severity rule, as always.
        // With absorbed members, the most capable tier any member needs (a route only raises a group, never below what its
        // other checks need); the route records the absorbed sources when a route set the tier.
        (string Tier, ReviewModelRoute Route) SeverityRoute(IReadOnlyList<ReviewCheck> members)
        {
            var plain = members.Where(c => RouteOf(c) is null).ToList();
            var routed = members.Select(RouteOf).OfType<ReviewModelRoute>().ToList();
            var severity = plain.Count > 0 || routed.Count == 0 ? ReviewModelRouting.SeverityTier(plain) : null;
            if (routed.Count == 0)
                return (severity!, ReviewModelRoute.Severity(severity!));
            var need = routed.MaxBy(r => Rank(r.Name))!.Name;
            // A severity tier missing from a custom tier list cannot be compared: keep it rather than risk lowering the group.
            if (severity is not null && (Rank(severity) < 0 || Rank(severity) >= Rank(need)))
                return (severity, ReviewModelRoute.Severity(severity));
            var sources = routed.Where(r => string.Equals(r.Name, need, StringComparison.OrdinalIgnoreCase)).Select(r => r.Source)
                .Distinct(StringComparer.Ordinal).OrderBy(SourceRank);
            return (need, new ReviewModelRoute(ReviewModelChoice.TierKind, need, string.Join('+', sources)));
        }

        void EmitGroup(string key, List<ReviewCheck> members, bool bypass, ReviewModelRoute? route, bool own = false)
        {
            if (members.Count == 0)
                return;
            var (tier, groupRoute) = route is null
                ? SeverityRoute(members)
                : (route.Kind == ReviewModelChoice.TierKind ? route.Name : ReviewModelRouting.SeverityTier(members), route);
            var routedFrom = members.Where(c => RouteOf(c) is not null).Select(c => c.Category).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal).ToList();
            groups.Add(new ReviewGroup(Unique(key, route is null ? "" : "@" + route.KeySuffix), members.Select(c => c.Id).ToList(), bypass, tier,
                members.Sum(Tokens))
            {
                Route = groupRoute,
                RoutedFrom = routedFrom.Count > 0 ? routedFrom : null,
                Own = own,
            });
        }

        // GitHub #153: merge: every check routed to this model shares one reviewer, ordered by category then id, split by the budget.
        void MergePartition(IReadOnlyList<ReviewCheck> part, ReviewModelRoute route)
        {
            var ordered = part.OrderBy(c => c.Category, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
            foreach (var split in Split(ordered, budget))
                EmitGroup(MergedKey, split, bypass: split.All(IsBypass), route);
        }

        void GroupPartition(IReadOnlyList<ReviewCheck> part, ReviewModelRoute? route)
        {
            void Emit(string key, List<ReviewCheck> members, bool bypass, bool own = false) => EmitGroup(key, members, bypass, route, own);

            var bypassOf = part.ToDictionary(c => c.Id,
                c => bypassCategories.FirstOrDefault(b => c.Flags.Contains(b, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);

            foreach (var category in bypassCategories)
            {
                var members = part.Where(c => string.Equals(bypassOf[c.Id], category, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
                foreach (var split in Split(members, budget))
                    Emit(category, split, bypass: true);
            }

            var own = part.Where(c => bypassOf[c.Id] is null
                    && (c.OwnGroup || ownGroupChecks?.Contains(c.Id, StringComparer.OrdinalIgnoreCase) == true))
                .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            foreach (var check in own)
                Emit(check.Id.ToLowerInvariant(), [check], bypass: false, own: true);

            var bin = new List<ReviewCheck>();
            var binCategories = new List<string>();
            var binTokens = 0;
            foreach (var category in part.Where(c => bypassOf[c.Id] is null && !own.Contains(c)).GroupBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var members = category.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
                var tokens = members.Sum(Tokens);
                if (binTokens + tokens <= budget)
                {
                    bin.AddRange(members);
                    binCategories.Add(category.Key);
                    binTokens += tokens;
                    continue;
                }

                Emit(string.Join('+', binCategories), bin, bypass: false);
                bin = [];
                binCategories = [];
                binTokens = 0;
                if (tokens <= budget)
                {
                    bin.AddRange(members);
                    binCategories.Add(category.Key);
                    binTokens = tokens;
                    continue;
                }

                foreach (var split in Split(members, budget))
                    Emit(category.Key, split, bypass: false);
            }

            Emit(string.Join('+', binCategories), bin, bypass: false);
        }
    }

    /// <param name="routes">
    /// GitHub #153: each check's own route. A check whose own route is the group's chosen model keeps the group's route (as
    /// before); a check absorbed into a group of another model takes its own route; the rest follow the severity rule per check.
    /// </param>
    internal static IReadOnlyList<ReviewGroup> PerCheck(IReadOnlyList<ReviewGroup> groups, IReadOnlyList<ReviewCheck> checks,
        IReadOnlyDictionary<string, ReviewModelRoute>? routes = null)
    {
        var byId = checks.ToDictionary(check => check.Id, StringComparer.OrdinalIgnoreCase);
        return groups.SelectMany(group => group.CheckIds.Select(id =>
        {
            var check = byId[id];
            var severityTier = check.Severity >= ReviewSeverity.Major ? DeepTier : StandardTier;
            ReviewModelRoute? own = null;
            routes?.TryGetValue(id, out own);
            // GitHub #143: a group on a chosen model keeps it for each of its checks; the severity rule is per check.
            var route = group.Route is { IsSeverity: false } chosen && (routes is null || own?.ChoiceKey == chosen.ChoiceKey) ? chosen
                : own ?? ReviewModelRoute.Severity(severityTier);
            var tier = route is { IsSeverity: false, Kind: ReviewModelChoice.TierKind } ? route.Name : severityTier;
            var key = "check-" + check.Id.ToLowerInvariant();
            if (key.Length > MaxGroupKeyLength)
                key = "check-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            return new ReviewGroup(key, [id], group.Bypass, tier, Tokens(check))
            {
                Route = route,
                RoutedFrom = own is null ? null : [check.Category],
            };
        })).ToArray();
    }

    /// <summary>Expands tier groups after their final keys and check assignments are known.</summary>
    internal static IReadOnlyList<ReviewGroup> ExpandReviewerCounts(IReadOnlyList<ReviewGroup> groups, IReadOnlyDictionary<string, int> counts)
    {
        if (counts.Count == 0)
            return groups;

        // Reserve every first-pass key before assigning replicas, including the shadow namespace.
        var keys = groups.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expanded = new List<ReviewGroup>();
        foreach (var group in groups)
        {
            expanded.Add(group);
            if (group.EffectiveRoute.Kind != ReviewModelChoice.TierKind)
                continue;

            var count = Math.Clamp(counts.GetValueOrDefault(group.Tier, 1), 1, ReviewBundleModels.MaxReviewerCount);
            var number = 2;
            for (var pass = 1; pass < count; pass++)
            {
                string key;
                do
                {
                    var suffix = FormattableString.Invariant($"-replica-{number++}");
                    key = group.Key.Length + suffix.Length <= MaxGroupKeyLength
                        ? group.Key + suffix
                        : (group.Shadow ? ReviewGroup.ShadowPrefix : "") + "reviewer-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(group.Key))) + suffix;
                }
                while (!keys.Add(key));

                expanded.Add(group with { Key = key, OriginalGroupKey = group.Key });
            }
        }

        return expanded;
    }

    /// <summary>GitHub #153: the key of a merged reviewer (<c>routed@cheap</c>, <c>routed-2@cheap</c>) under <see cref="ReviewRoutedGrouping.Merge"/>.</summary>
    public const string MergedKey = "routed";

    /// <summary>A check's share of a group suffix: its title and every <c>@model</c> section but the selector, at four characters a token.</summary>
    public static int Tokens(ReviewCheck check) =>
        Math.Max(1, (check.Title.Length + check.ModelSections.Where(s => s.Name != "Selector").Sum(s => s.Name.Length + s.Body.Length)) / 4);

    private static int SourceRank(string source) => source switch
    {
        ReviewModelRoute.CheckSource => 0,
        ReviewModelRoute.FolderSource => 1,
        ReviewModelRoute.CategorySource => 2,
        _ => 3,
    };

    private static IEnumerable<List<ReviewCheck>> Split(List<ReviewCheck> members, int budget)
    {
        var part = new List<ReviewCheck>();
        var tokens = 0;
        foreach (var check in members)
        {
            var size = Tokens(check);
            if (part.Count > 0 && tokens + size > budget)
            {
                yield return part;
                part = [];
                tokens = 0;
            }

            part.Add(check);
            tokens += size;
        }

        if (part.Count > 0)
            yield return part;
    }
}
