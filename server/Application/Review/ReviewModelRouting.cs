using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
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

    /// <summary>GitHub #179: a guard's minimum tier raised the route (<c>minModelTier</c>).</summary>
    public const string GuardSource = "guard";

    /// <summary>GitHub #389: the coverage fallback check, on <c>Review:Policy:Coverage:FallbackTier</c>.</summary>
    public const string CoverageSource = "coverage";

    [JsonIgnore]
    public bool IsSeverity => Source == SeveritySource;

    /// <summary>
    /// GitHub #153: for a chain route, the tier whose reviewer agent answers when the chain gives no usable answer; null when
    /// there is none (the reviewer then fails, as before).
    /// </summary>
    public string? Fallback { get; init; }

    /// <summary>
    /// The model part alone: two routes with the same choice share a reviewer, whatever their sources. GitHub #153: a chain's
    /// fallback tier is part of the choice.
    /// </summary>
    [JsonIgnore]
    public string ChoiceKey => ($"{Kind}:{Name}" + (Fallback is null ? "" : $">{Fallback}")).ToLowerInvariant();

    /// <summary>What a group key carries after <c>@</c>: the tier name, else <c>chain-&lt;name&gt;</c> or <c>profile-&lt;name&gt;</c>.</summary>
    [JsonIgnore]
    public string KeySuffix => Kind == ReviewModelChoice.TierKind ? Name.ToLowerInvariant() : $"{Kind}-{Name}".ToLowerInvariant();

    /// <summary><c>tier cheap from check</c>; GitHub #153: <c>chain completions-cheap from folder, fallback tier deep</c>.</summary>
    public string Describe() => $"{Kind} {Name} from {Source}" + (Fallback is null ? "" : $", fallback tier {Fallback}");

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
    public static ReviewModelRoute? Resolve(ReviewCheck check, ReviewReviewerSettings? settings) => Resolve(check, settings, null);

    private static ReviewModelRoute? Resolve(ReviewCheck check, ReviewReviewerSettings? settings, ReviewBundleModelResolution? models)
    {
        if (check.Model is { } own)
            return Route(own, ReviewModelRoute.CheckSource, settings, models);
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
            return Route(path, ReviewModelRoute.FolderSource, settings);

        if (settings.Categories.TryGetValue(check.Category, out var row) && Choice(row) is { } category)
            return Route(category, ReviewModelRoute.CategorySource, settings);
        return null;
    }

    /// <summary>GitHub #153: a chain route takes its own fallback tier, else <c>Review:Reviewers:ChainFallback</c>.</summary>
    private static ReviewModelRoute Route(ReviewModelChoice choice, string source, ReviewReviewerSettings? settings, ReviewBundleModelResolution? models = null) =>
        new(choice.Kind, choice.Kind == ReviewModelChoice.TierKind ? models?.CanonicalTier(choice.Name) ?? choice.Name : choice.Name, source)
        {
            Fallback = choice.Kind != ReviewModelChoice.ChainKind ? null
                : (choice.Fallback ?? settings?.ChainFallback) is { } tier && !string.IsNullOrWhiteSpace(tier)
                    ? (models?.CanonicalTier(tier) ?? tier).Trim().ToLowerInvariant()
                : null,
        };

    /// <summary>The routes of every check that has one, by check id; checks on the severity rule are left out.</summary>
    public static IReadOnlyDictionary<string, ReviewModelRoute> ResolveAll(IEnumerable<ReviewCheck> checks, ReviewReviewerSettings? settings) =>
        ResolveAll(checks, settings, null);

    internal static IReadOnlyDictionary<string, ReviewModelRoute> ResolveAll(IEnumerable<ReviewCheck> checks, ReviewBundleModelResolution models) =>
        ResolveAll(checks, models.Settings, models);

    private static IReadOnlyDictionary<string, ReviewModelRoute> ResolveAll(IEnumerable<ReviewCheck> checks, ReviewReviewerSettings? settings,
        ReviewBundleModelResolution? models)
    {
        var routes = new Dictionary<string, ReviewModelRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks)
        {
            if (Resolve(check, settings, models) is { } route)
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
                ReviewModelRoute.CoverageSource => "Review:Policy:Coverage:FallbackTier",
                _ => route.Source,
            };
            if (route.Kind == ReviewModelChoice.TierKind && !agents.IsKnownTier(route.Name))
                problems.Add($"{where}: model tier '{route.Name}' (from {origin}) is not a configured tier; use one of " +
                    $"{string.Join(", ", agents.EffectiveTiers)} or add it to {ReviewAgentSettings.SectionName}:Tiers.");
            else if (route.Kind == ReviewModelChoice.ChainKind && chainConfigured is not null && !chainConfigured(route.Name))
                problems.Add($"{where}: model chain '{route.Name}' (from {origin}) is not configured in Review:Completions:Chains.");
            // GitHub #153: a chain's fallback tier must be a configured tier.
            if (route.Fallback is { } fallback && !agents.IsKnownTier(fallback))
                problems.Add($"{where}: fallback tier '{fallback}' of chain '{route.Name}' is not a configured tier; use one of " +
                    $"{string.Join(", ", agents.EffectiveTiers)} or add it to {ReviewAgentSettings.SectionName}:Tiers.");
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
        else if (source.StartsWith(ReviewSources.SourcePrefix, StringComparison.Ordinal) || source.StartsWith(ReviewCheck.BundlePrefix, StringComparison.Ordinal))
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
            return ReviewModelChoice.Chain(row.Chain.Trim()) with { Fallback = string.IsNullOrWhiteSpace(row.Fallback) ? null : row.Fallback.Trim() };
        if (!string.IsNullOrWhiteSpace(row.Profile))
            return ReviewModelChoice.Profile(Interfaces.ReviewCliProfiles.Find(row.Profile)?.Name ?? row.Profile.Trim());
        return null;
    }
}
