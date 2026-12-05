using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #143: the reviewer model a check (or a group of checks) resolved to and where the choice came from.
/// <see cref="Kind"/> is <c>tier</c>, <c>chain</c> or <c>profile</c> (<see cref="ReviewModelChoice"/>); <see cref="Source"/> is
/// <c>check</c> (front matter), <c>folder</c> (<c>Review:Reviewers:Paths</c>), <c>category</c> (<c>Review:Reviewers:Categories</c>)
/// or <c>severity</c> (the default rule: <c>deep</c> for major or worse, else <c>standard</c>).
/// </summary>
public sealed record ReviewModelRoute(string Kind, string Name, string Source)
{
    public const string CheckSource = "check";
    public const string FolderSource = "folder";
    public const string CategorySource = "category";
    public const string SeveritySource = "severity";

    [JsonIgnore]
    public bool IsSeverity => Source == SeveritySource;

    /// <summary>The model part alone: two routes with the same choice share a reviewer, whatever their sources.</summary>
    [JsonIgnore]
    public string ChoiceKey => $"{Kind}:{Name}".ToLowerInvariant();

    /// <summary>What a group key carries after <c>@</c>: the tier name, else <c>chain-&lt;name&gt;</c> or <c>profile-&lt;name&gt;</c>.</summary>
    [JsonIgnore]
    public string KeySuffix => Kind == ReviewModelChoice.TierKind ? Name.ToLowerInvariant() : $"{Kind}-{Name}".ToLowerInvariant();

    /// <summary><c>tier cheap from check</c>.</summary>
    public string Describe() => $"{Kind} {Name} from {Source}";

    public static ReviewModelRoute Severity(string tier) => new(ReviewModelChoice.TierKind, tier, SeveritySource);
}

/// <summary>
/// GitHub #143: per-check reviewer model selection. A check's model comes from, most specific first: its <c>model:</c> front
/// matter, the most specific <c>Review:Reviewers:Paths</c> glob matching its folder, its category's
/// <c>Review:Reviewers:Categories</c> row, else the severity rule (<see cref="Resolve"/> returns null and grouping applies it
/// per group, as before). Pure.
/// </summary>
public static class ReviewModelRouting
{
    /// <summary>The route for <paramref name="check"/>, or null when only the severity rule applies.</summary>
    public static ReviewModelRoute? Resolve(ReviewCheck check, ReviewReviewerSettings? settings)
    {
        if (check.Model is { } own)
            return new ReviewModelRoute(own.Kind, own.Name, ReviewModelRoute.CheckSource);
        if (settings is null)
            return null;

        var folder = FolderOf(check);
        var path = settings.Paths
            .Where(p => !string.IsNullOrWhiteSpace(p.Key) && GlobMatches(p.Key.Trim(), folder))
            .OrderByDescending(p => p.Key.Count(c => c is not '*' and not '?'))
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => Choice(p.Value))
            .FirstOrDefault(c => c is not null);
        if (path is not null)
            return new ReviewModelRoute(path.Kind, path.Name, ReviewModelRoute.FolderSource);

        if (settings.Categories.TryGetValue(check.Category, out var row) && Choice(row) is { } category)
            return new ReviewModelRoute(category.Kind, category.Name, ReviewModelRoute.CategorySource);
        return null;
    }

    /// <summary>The routes of every check that has one, by check id; checks on the severity rule are left out.</summary>
    public static IReadOnlyDictionary<string, ReviewModelRoute> ResolveAll(IEnumerable<ReviewCheck> checks, ReviewReviewerSettings? settings)
    {
        var routes = new Dictionary<string, ReviewModelRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks)
        {
            if (Resolve(check, settings) is { } route)
                routes[check.Id] = route;
        }

        return routes;
    }

    /// <summary>
    /// Why the routes cannot run, one line per check: a tier that <paramref name="agents"/> does not list, or a chain that
    /// <paramref name="chainConfigured"/> says is not configured (skipped when it is null). Empty when every route can run.
    /// </summary>
    public static IReadOnlyList<string> Problems(IReadOnlyDictionary<string, ReviewModelRoute> routes, IReadOnlyList<ReviewCheck> checks,
        ReviewAgentSettings agents, Func<string, bool>? chainConfigured)
    {
        var byId = checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var (id, route) in routes.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var where = byId.TryGetValue(id, out var check) ? $"{id} ({check.Source})" : id;
            var origin = route.Source switch
            {
                ReviewModelRoute.CheckSource => "its front matter",
                ReviewModelRoute.FolderSource => ReviewReviewerSettings.SectionName + ":Paths",
                ReviewModelRoute.CategorySource => ReviewReviewerSettings.SectionName + ":Categories",
                _ => route.Source,
            };
            if (route.Kind == ReviewModelChoice.TierKind && !agents.IsKnownTier(route.Name))
                problems.Add($"{where}: model tier '{route.Name}' (from {origin}) is not a configured tier; use one of " +
                    $"{string.Join(", ", agents.EffectiveTiers)} or add it to {ReviewAgentSettings.SectionName}:Tiers.");
            else if (route.Kind == ReviewModelChoice.ChainKind && chainConfigured is not null && !chainConfigured(route.Name))
                problems.Add($"{where}: model chain '{route.Name}' (from {origin}) is not configured in Review:Completions:Chains.");
        }

        return problems;
    }

    /// <summary>
    /// The folder of the check file relative to its checks root, with <c>/</c> separators: <c>style/imported</c> for
    /// <c>.antiphon/review/checks/style/imported/CHK-1.md</c>, <c>instance:style/CHK-1.md</c>, <c>seed:style/CHK-1.md</c> or
    /// <c>source:acme@abc:style/CHK-1.md</c>; empty for a file at the root.
    /// </summary>
    public static string FolderOf(ReviewCheck check)
    {
        var source = check.Source.Replace('\\', '/');
        string relative;
        if (source.StartsWith(ReviewCheckCatalogue.RepoChecksDirectory + "/", StringComparison.Ordinal))
            relative = source[(ReviewCheckCatalogue.RepoChecksDirectory.Length + 1)..];
        else if (source.StartsWith(ReviewSources.SourcePrefix, StringComparison.Ordinal))
            relative = source[(source.LastIndexOf(':') + 1)..];
        else if (source.StartsWith("seed:", StringComparison.Ordinal) || source.StartsWith("instance:", StringComparison.Ordinal))
            relative = source[(source.IndexOf(':') + 1)..];
        else
            relative = source;
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative[..slash];
    }

    /// <summary>
    /// A folder glob: <c>*</c> is any run within one folder name, <c>?</c> one character, <c>**</c> any run across folders;
    /// a trailing <c>/**</c> also matches the folder itself. Case-sensitive, like the repo paths it reads.
    /// </summary>
    public static bool GlobMatches(string pattern, string folder)
    {
        var glob = pattern.Replace('\\', '/').Trim('/');
        var tail = glob.EndsWith("/**", StringComparison.Ordinal);
        if (tail)
            glob = glob[..^3];
        var regex = "^" + Regex.Escape(glob).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")
            .Replace("\u0001", ".*") + (tail ? "(/.*)?" : "") + "$";
        return Regex.IsMatch(folder, regex, RegexOptions.CultureInvariant);
    }

    /// <summary>The tier the severity rule gives <paramref name="checks"/>: <c>deep</c> when any is major or worse, else <c>standard</c>.</summary>
    public static string SeverityTier(IEnumerable<ReviewCheck> checks) =>
        checks.Any(c => c.Severity >= ReviewSeverity.Major) ? ReviewGrouping.DeepTier : ReviewGrouping.StandardTier;

    private static ReviewModelChoice? Choice(ReviewModelRouteSettings row)
    {
        if (!string.IsNullOrWhiteSpace(row.Tier))
            return ReviewModelChoice.Tier(row.Tier.Trim().ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(row.Chain))
            return ReviewModelChoice.Chain(row.Chain.Trim());
        if (!string.IsNullOrWhiteSpace(row.Profile))
            return ReviewModelChoice.Profile(Interfaces.ReviewCliProfiles.Find(row.Profile)?.Name ?? row.Profile.Trim());
        return null;
    }
}
