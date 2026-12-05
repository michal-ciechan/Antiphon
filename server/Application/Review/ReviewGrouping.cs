using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One reviewer group: its checks, whether it is a bypass group, its tier and its suffix size.</summary>
public sealed record ReviewGroup(string Key, IReadOnlyList<string> CheckIds, bool Bypass, string Tier, int Tokens)
{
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
}

/// <summary>
/// Grouping (design 4.5): selected checks are bin-packed into reviewer groups by category affinity
/// and the group-suffix token budget. A check in a bypass category always goes into that category's
/// own group. A group's tier comes from its most severe check (blast radius raises it later). Pure.
/// GitHub #143: checks whose model was chosen by front matter, folder or category (<see cref="ReviewModelRouting"/>) are
/// grouped apart, one partition per model, so checks with different resolved models never share a reviewer. Their group
/// keys carry the model after <c>@</c> (<c>style@cheap</c>, <c>naming@chain-completions-cheap</c>); groups on the severity
/// rule keep the keys they always had.
/// </summary>
public static class ReviewGrouping
{
    public const string DeepTier = "deep";
    public const string StandardTier = "standard";

    /// <param name="ownGroupChecks">
    /// GitHub #73: check ids that get a reviewer of their own (as does a check with <c>group: own</c>), without the
    /// posting and verification rules of a bypass category. A bypass check stays in its bypass group.
    /// </param>
    /// <param name="routes">GitHub #143: the chosen model per check id; a check with no row follows the severity rule.</param>
    public static IReadOnlyList<ReviewGroup> Group(IReadOnlyList<ReviewCheck> checks, IReadOnlyList<string> bypassCategories, int tokenBudget,
        IReadOnlyCollection<string>? ownGroupChecks = null, IReadOnlyDictionary<string, ReviewModelRoute>? routes = null)
    {
        var budget = Math.Max(1, tokenBudget);
        var groups = new List<ReviewGroup>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ReviewModelRoute? RouteOf(ReviewCheck check) => routes is not null && routes.TryGetValue(check.Id, out var route) ? route : null;

        // The severity partition first, with the keys and order it always had; then one partition per chosen model.
        var partitions = checks.GroupBy(c => RouteOf(c)?.ChoiceKey ?? "")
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

            GroupPartition(members, route);
        }

        return groups;

        void GroupPartition(IReadOnlyList<ReviewCheck> part, ReviewModelRoute? route)
        {
            var suffix = route is null ? "" : "@" + route.KeySuffix;

            string Unique(string key)
            {
                var candidate = key + suffix;
                for (var n = 2; !keys.Add(candidate); n++)
                    candidate = $"{key}-{n}{suffix}";
                return candidate;
            }

            void Emit(string key, List<ReviewCheck> members, bool bypass)
            {
                if (members.Count == 0)
                    return;
                var severityTier = members.Any(c => c.Severity >= ReviewSeverity.Major) ? DeepTier : StandardTier;
                var tier = route is { Kind: ReviewModelChoice.TierKind } ? route.Name : severityTier;
                groups.Add(new ReviewGroup(Unique(key), members.Select(c => c.Id).ToList(), bypass, tier, members.Sum(Tokens))
                {
                    Route = route ?? ReviewModelRoute.Severity(severityTier),
                });
            }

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
                Emit(check.Id.ToLowerInvariant(), [check], bypass: false);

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

    internal static IReadOnlyList<ReviewGroup> PerCheck(IReadOnlyList<ReviewGroup> groups, IReadOnlyList<ReviewCheck> checks)
    {
        var byId = checks.ToDictionary(check => check.Id, StringComparer.OrdinalIgnoreCase);
        return groups.SelectMany(group => group.CheckIds.Select(id =>
        {
            var check = byId[id];
            var severityTier = check.Severity >= ReviewSeverity.Major ? DeepTier : StandardTier;
            // GitHub #143: a group on a chosen model keeps it for each of its checks; the severity rule is per check.
            var route = group.Route is { IsSeverity: false } chosen ? chosen : ReviewModelRoute.Severity(severityTier);
            var tier = route is { IsSeverity: false, Kind: ReviewModelChoice.TierKind } ? route.Name : severityTier;
            var key = "check-" + check.Id.ToLowerInvariant();
            if (key.Length > 200)
                key = "check-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            return new ReviewGroup(key, [id], group.Bypass, tier, Tokens(check)) { Route = route };
        })).ToArray();
    }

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
